using System.Data;
using System.Text;
using HT_Secim_API.Model;
using Microsoft.Data.SqlClient;

namespace HT_Secim_API.Veri;

/// <summary>
/// Ajanstan gelen tam anlik goruntuyu veritabanina uygular.
///
/// Uc kural bu sinifin tamamini belirliyor:
///
///   1. ATOMIK - ya hepsi ya hicbiri. Yayin, yarim uygulanmis bir veriyi
///      ekrana veremez.
///   2. TEK SURUM ARTISI - aktarim boyunca surum baskilanir, sonunda bir
///      kez artar. C ekrani ya tamamen eskiyi ya tamamen yeniyi gorur.
///   3. GERI GITME KAYNAGA GORE -
///      XML gibi dosya kaynaklarinda acilan sandik ve oylar azalamaz:
///      gec gelen eski dosya ve ajans sifirlanmasi gibi hatalarin cogunu
///      bu yakaliyor.
///      SQL kaynaginda eski veri gelemez (her okuma kaynagin o anki hali),
///      azalma ajans DUZELTMESI demek: uyariyla kabul ediliyor. Yalnizca
///      toplu cokus (il sifirlanmasi, buyuk toplam dusus) reddediliyor.
///
/// Dogrulama YAZMADAN ONCE, ayni transaction icinde yapiliyor: gecici
/// tablolara yuklenip canli tabloyla karsilastiriliyor, sorun varsa
/// geri aliniyor.
/// </summary>
public sealed class BeslemeDeposu
{
    private readonly string baglanti;
    private readonly ILogger<BeslemeDeposu> log;

    /// <summary> Azalmanin duzeltme sayildigi kaynaklarin on ekleri (SQL/2 -> "SQL"). </summary>
    private readonly string[] duzeltmeKaynaklari;

    /// <summary> Bir secimde toplam acilan sandik ya da toplam oy bu yuzdeden fazla duserse cokus. </summary>
    private readonly double cokusYuzde;

    /// <summary> Acilan sandigi sifira inen il sayisi buna ulasirsa cokus. </summary>
    private readonly int cokusSifirlananIl;

    /// <summary>
    /// Bir secimde tek basina paketi reddettirecek il (acilan sandigi sifira
    /// inen ya da kendi dususu secim toplaminin CokusYuzde'sini asan) sayisi
    /// en fazla bu kadarsa paket reddedilmez: o iller bu tur BEKLETILIR
    /// (yazilmaz, son saglam haliyle kalir), geri kalan iller uygulanir. Tek
    /// il butun secimi durdurmasin diye. Daha fazlasi il sorunu degil
    /// cokustur: red.
    /// 0 yazilirsa kapali (eski davranis: tek il paketi reddettirir).
    /// </summary>
    private readonly int sifirlananIlBekletme;

    private readonly BeslemeNabzi nabiz;

    public BeslemeDeposu(IConfiguration yapilandirma, ILogger<BeslemeDeposu> log, BeslemeNabzi nabiz)
    {
        this.log = log;
        this.nabiz = nabiz;

        baglanti = yapilandirma.GetConnectionString("HtSecim")
                   ?? throw new InvalidOperationException(
                       "appsettings.json icinde ConnectionStrings:HtSecim tanimli degil.");

        duzeltmeKaynaklari = (yapilandirma["HtSecim:DuzeltmeKabulKaynaklari"] ?? "SQL")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        cokusYuzde        = yapilandirma.GetValue("HtSecim:CokusYuzde", 1.0);
        cokusSifirlananIl = yapilandirma.GetValue("HtSecim:CokusSifirlananIl", 1);
        sifirlananIlBekletme = yapilandirma.GetValue("HtSecim:SifirlananIlBekletme", 10);

        log.LogInformation(
            "Geri gitme: duzeltme kabul edilen kaynaklar [{Kaynaklar}], cokus esigi %{Yuzde} / {Il} il, " +
            "sifirlanan il bekletme siniri {Bekletme}",
            string.Join(", ", duzeltmeKaynaklari), cokusYuzde, cokusSifirlananIl, sifirlananIlBekletme);
    }

    private bool DuzeltmeKabulEdilir(string kaynak) =>
        duzeltmeKaynaklari.Any(k => kaynak.StartsWith(k, StringComparison.OrdinalIgnoreCase));

    public async Task<BeslemeCevabi> UygulaAsync(BeslemeIstegi istek, CancellationToken iptal)
    {
        BeslemeCevabi cevap = new();

        // --- once dosyanin kendi ic tutarliligi; veritabanina hic gitmeden
        string? icHata = IcTutarlilik(istek, cevap);

        if (icHata is not null)
        {
            cevap.Aciklama = icHata;
            await GecmiseYazAsync(istek, cevap, iptal);
            return cevap;
        }

        await using SqlConnection cn = new(baglanti);
        await cn.OpenAsync(iptal);

        await using SqlTransaction tx = (SqlTransaction)await cn.BeginTransactionAsync(iptal);

        bool baskilandi = false;

        try
        {
            await GeciciTablolarAsync(cn, tx, iptal);
            await YukleAsync(cn, tx, istek, iptal);

            // --- geri gitme ve bilinmeyen kod kontrolleri
            string? redSebebi = await CanliylaKarsilastirAsync(cn, tx, istek, cevap, iptal);

            if (redSebebi is not null)
            {
                await tx.RollbackAsync(iptal);

                cevap.Aciklama = redSebebi;
                await GecmiseYazAsync(istek, cevap, iptal);
                return cevap;
            }

            // --- uygulama: buradan sonrasi tek parca
            await Calistir(cn, tx, "EXEC dbo.sp_BeslemeBaslat;", iptal);
            baskilandi = true;

            cevap.IlSayisi = await Calistir(cn, tx, SQL_ILSONUC_MERGE, iptal);
            cevap.OySatiri = await Calistir(cn, tx, SQL_OY_MERGE, iptal);
            await Calistir(cn, tx, SQL_VEKIL, iptal);

            if (DuzeltmeKabulEdilir(istek.Kaynak))
                await KaldirilanlariBildirAsync(cn, tx, cevap, iptal);

            string aciklama = $"besleme {istek.Kaynak} #{istek.Sira}";

            await using (SqlCommand bitir = new("dbo.sp_BeslemeBitir", cn, tx)
                         { CommandType = CommandType.StoredProcedure })
            {
                bitir.Parameters.AddWithValue("@aciklama", aciklama);
                await bitir.ExecuteNonQueryAsync(iptal);
            }

            baskilandi = false;

            cevap.Surum = await SurumOkuAsync(cn, tx, iptal);
            cevap.Kabul = true;
            cevap.Aciklama = $"{cevap.IlSayisi} il / {cevap.OySatiri} oy satiri uygulandi";

            await tx.CommitAsync(iptal);
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(iptal); } catch { /* baglanti zaten kopmus olabilir */ }

            log.LogError(ex, "Besleme uygulanamadi. Kaynak {Kaynak} #{Sira}", istek.Kaynak, istek.Sira);

            cevap.Kabul = false;
            cevap.Aciklama = "Veritabani hatasi: " + ex.Message;
        }
        finally
        {
            // Baskilama bayragi baglantiya yapisik: temizlenmezse bu
            // baglanti havuzdan bir daha alindiginda surum artirmaz
            // hale gelir ve ekran guncellenmeyi sessizce birakir.
            if (baskilandi) await BaskilamayiKaldirAsync(cn, iptal);
        }

        await GecmiseYazAsync(istek, cevap, iptal);
        return cevap;
    }

    // ------------------------------------------------------- ic tutarlilik

    /// <summary>
    /// Dosyanin kendi icinde tutarli olup olmadigi. Veritabanina hic
    /// gidilmeden bakiliyor; bozuk dosya SQL'i hic mesgul etmesin.
    ///
    /// Red sebebi doner, sorun yoksa null.
    /// </summary>
    private static string? IcTutarlilik(BeslemeIstegi istek, BeslemeCevabi cevap)
    {
        if (istek.Secimler.Count == 0) return "Istekte secim yok.";

        foreach (BeslemeSecim secim in istek.Secimler)
        {
            if (string.IsNullOrWhiteSpace(secim.Kod)) return "Secim kodu bos.";
            if (secim.Iller.Count == 0) return $"{secim.Kod}: il yok.";

            foreach (BeslemeIl il in secim.Iller)
            {
                string nerede = $"{secim.Kod}/{il.Plaka}";

                // TURKIYE satiri illerden hesaplaniyor, disaridan gelemez.
                if (il.Plaka == 0)
                    return $"{nerede}: TURKIYE satiri (plaka 0) beslemeden gonderilemez.";

                if (il.ToplamSandik < 0 || il.AcilanSandik < 0)
                    return $"{nerede}: sandik sayisi negatif.";

                if (il.ToplamSandik > 0 && il.AcilanSandik > il.ToplamSandik)
                    return $"{nerede}: acilan sandik ({il.AcilanSandik}) toplamdan ({il.ToplamSandik}) fazla.";

                long oyToplami = 0;

                foreach (BeslemeOy oy in il.Oylar)
                {
                    if (oy.Sayi < 0) return $"{nerede}/{oy.Kod}: oy negatif.";
                    oyToplami += oy.Sayi;
                }

                // Ajansin bildirdigi gecerli oy, kalemlerin toplamindan
                // kucuk olamaz. Esit olmasi da gerekmiyor - ajans bazi
                // kucuk partileri gondermeyebilir.
                if (il.GecerliOy > 0 && oyToplami > il.GecerliOy)
                    return $"{nerede}: oylarin toplami ({oyToplami}) gecerli oydan ({il.GecerliOy}) fazla.";

                if (il.SecmenSayisi > 0 && oyToplami + il.GecersizOy > il.SecmenSayisi)
                    return $"{nerede}: kullanilan oy secmen sayisini asiyor.";
            }
        }

        return null;
    }

    // --------------------------------------------------------- yukleme

    private static async Task GeciciTablolarAsync(SqlConnection cn, SqlTransaction tx, CancellationToken iptal)
    {
        // Gecici tablolar kalici staging yerine tercih edildi: iki besleme
        // ayni anda gelirse birbirinin satirlarini gormezler.
        await Calistir(cn, tx, @"
CREATE TABLE #Gelen
(
    secimKod     NVARCHAR(32) NOT NULL,
    plaka        INT          NOT NULL,
    toplamSandik INT          NOT NULL,
    acilanSandik INT          NOT NULL,
    secmenSayisi BIGINT       NOT NULL,
    gecersizOy   BIGINT       NOT NULL,
    gecerliOy    BIGINT       NOT NULL,
    PRIMARY KEY (secimKod, plaka)
);

CREATE TABLE #GelenOy
(
    secimKod NVARCHAR(32) NOT NULL,
    plaka    INT          NOT NULL,
    kod      NVARCHAR(32) NOT NULL,
    oy       BIGINT       NOT NULL,
    vekil    INT          NULL,
    PRIMARY KEY (secimKod, plaka, kod)
);

CREATE TABLE #Kaldirilan
(
    secimKod NVARCHAR(32) NOT NULL,
    plaka    INT          NOT NULL,
    kod      NVARCHAR(32) NOT NULL,
    oy       BIGINT       NOT NULL,
    PRIMARY KEY (secimKod, plaka, kod)
);", iptal);
    }

    private static async Task YukleAsync(SqlConnection cn, SqlTransaction tx,
        BeslemeIstegi istek, CancellationToken iptal)
    {
        DataTable iller = new();
        iller.Columns.Add("secimKod", typeof(string));
        iller.Columns.Add("plaka", typeof(int));
        iller.Columns.Add("toplamSandik", typeof(int));
        iller.Columns.Add("acilanSandik", typeof(int));
        iller.Columns.Add("secmenSayisi", typeof(long));
        iller.Columns.Add("gecersizOy", typeof(long));
        iller.Columns.Add("gecerliOy", typeof(long));

        DataTable oylar = new();
        oylar.Columns.Add("secimKod", typeof(string));
        oylar.Columns.Add("plaka", typeof(int));
        oylar.Columns.Add("kod", typeof(string));
        oylar.Columns.Add("oy", typeof(long));
        oylar.Columns.Add("vekil", typeof(int));

        foreach (BeslemeSecim secim in istek.Secimler)
        foreach (BeslemeIl il in secim.Iller)
        {
            iller.Rows.Add(secim.Kod, il.Plaka, il.ToplamSandik,
                il.AcilanSandik, il.SecmenSayisi, il.GecersizOy, il.GecerliOy);

            foreach (BeslemeOy oy in il.Oylar)
                oylar.Rows.Add(secim.Kod, il.Plaka, oy.Kod, oy.Sayi, (object?)oy.Vekil ?? DBNull.Value);
        }

        await KopyalaAsync(cn, tx, iller, "#Gelen", iptal);
        await KopyalaAsync(cn, tx, oylar, "#GelenOy", iptal);
    }

    private static async Task KopyalaAsync(SqlConnection cn, SqlTransaction tx,
        DataTable tablo, string hedef, CancellationToken iptal)
    {
        using SqlBulkCopy kopya = new(cn, SqlBulkCopyOptions.Default, tx)
        {
            DestinationTableName = hedef,
            BulkCopyTimeout = 60
        };

        foreach (DataColumn sutun in tablo.Columns)
            kopya.ColumnMappings.Add(sutun.ColumnName, sutun.ColumnName);

        await kopya.WriteToServerAsync(tablo, iptal);
    }

    // ------------------------------------------------------- dogrulama

    /// <summary>
    /// Gelen veriyi canlı veriyle karsilastirir.
    ///
    /// GERI GITME (kaynaga gore):
    ///
    ///   Dosya kaynagi (XML): bir ilde acilan sandik ya da bir kalemin oyu
    ///   kayitli degerden dusukse dosyanin TAMAMI reddedilir. Orada dusus
    ///   buyuk ihtimalle gec gelen eski dosya.
    ///
    ///   SQL kaynagi: dusus ajansin duzeltmesi, kabul edilip UYARI olarak
    ///   bildiriliyor. Acilan sandigi sifira inen ya da kendi dususu tek
    ///   basina cokus esigini asan il BEKLETILIYOR (o il yazilmaz, digerleri
    ///   uygulanir). Yalnizca toplu cokus reddediliyor: cok sayida ilin
    ///   sorunlu olmasi ya da kucuk dususlerin toplamda esigi asmasi.
    ///
    /// Bilinmeyen secim / il / kalem kodu reddettirmiyor, uyari uretiyor:
    /// ajans yeni bir parti eklediginde butun gece durmamali.
    /// </summary>
    private async Task<string?> CanliylaKarsilastirAsync(SqlConnection cn, SqlTransaction tx,
        BeslemeIstegi istek, BeslemeCevabi cevap, CancellationToken iptal)
    {
        if (DuzeltmeKabulEdilir(istek.Kaynak))
        {
            // Kaynakta kaldirilan kalemler "0 oy" olarak pakete eklenir; boylece
            // asagidaki butun dusus kontrollerinden (il bekletme, cokus) gecerler.
            await KaldirilanSatirlariEkleAsync(cn, tx, iptal);

            await SorunluIlleriBekletAsync(cn, tx, istek, cevap, iptal);

            string? cokus = await CokusVarMiAsync(cn, tx, iptal);
            if (cokus is not null) return cokus;

            await DuzeltmeleriTopla(cn, tx, cevap, iptal);
        }
        else
        {
            // --- acilan sandik geriye gitmis mi
            string? geri = await TekDegerAsync(cn, tx, @"
SELECT TOP 1 CONCAT(g.secimKod, '/', g.plaka, ': acilan sandik ',
                    c.acilanSandik, ' -> ', g.acilanSandik, ' (geri gitti)')
  FROM #Gelen g
  JOIN dbo.IlSonucu c ON c.secimKod = g.secimKod AND c.plaka = g.plaka
 WHERE g.acilanSandik < c.acilanSandik;", iptal);

            if (geri is not null) return geri;

            // --- oy geriye gitmis mi
            geri = await TekDegerAsync(cn, tx, @"
SELECT TOP 1 CONCAT(g.secimKod, '/', g.plaka, '/', g.kod, ': oy ',
                    c.oy, ' -> ', g.oy, ' (geri gitti)')
  FROM #GelenOy g
  JOIN dbo.Oy c ON c.secimKod = g.secimKod AND c.plaka = g.plaka AND c.kod = g.kod
 WHERE g.oy < c.oy;", iptal);

            if (geri is not null) return geri;
        }

        // --- tanimsiz secim: bunlar yazilamaz, yabanci anahtar engeller
        string? tanimsizSecim = await TekDegerAsync(cn, tx, @"
SELECT TOP 1 CONCAT('tanimsiz secim kodu: ', g.secimKod)
  FROM #Gelen g
 WHERE NOT EXISTS (SELECT 1 FROM dbo.Secim s WHERE s.kod = g.secimKod);", iptal);

        if (tanimsizSecim is not null) return tanimsizSecim;

        // --- tanimsiz il
        string? tanimsizIl = await TekDegerAsync(cn, tx, @"
SELECT TOP 1 CONCAT('tanimsiz plaka: ', g.plaka)
  FROM #Gelen g
 WHERE NOT EXISTS (SELECT 1 FROM dbo.Il i WHERE i.plaka = g.plaka);", iptal);

        if (tanimsizIl is not null) return tanimsizIl;

        // --- tanimsiz kalem: uyari, red degil. Yazilmadan atiliyor.
        await UyarilariTopla(cn, tx, cevap, iptal);

        return null;
    }

    /// <summary>
    /// Tek basina butun paketi reddettirecek illeri paketten ayirir.
    ///
    /// Iki durum:
    ///   - ilin acilan sandigi SIFIRA indi (ajans ili sifirlamis ya da okuma
    ///     bozuk);
    ///   - ilin kendi dususu (acilan sandik ya da oy) secim toplaminin
    ///     CokusYuzde'sini TEK BASINA asiyor. Sifirlanan il yeniden saymaya
    ///     baslayip az sandikla geri geldiginde olan bu: il artik sifir degil
    ///     ama dususu hala cok buyuk.
    ///
    /// Ikisi de duzeltme sayilmaz, ama tek il yuzunden butun secimi reddetmek
    /// ekrani o il duzelene kadar dondururdu. Bunun yerine il bu tur yazilmaz:
    /// son saglam haliyle kalir, kaynakta eski seviyesine yaklasinca
    /// kendiliginden guncellenir. Boylece asagidaki cokus kontrolune yalnizca
    /// kucuk dususler kalir: onu tek il degil, ancak YAYGIN bir dusus tetikler.
    ///
    /// Bir secimde sinirdan fazla il bu durumdaysa dokunulmaz; bu il sorunu
    /// degil cokustur, onu cokus kontrolu reddeder.
    ///
    /// Bekletilen iller nabza da bildirilir: uzun surerse reji ve C ekraninda
    /// BESLEME UYARISI olarak gorunur.
    /// </summary>
    private async Task SorunluIlleriBekletAsync(SqlConnection cn, SqlTransaction tx,
        BeslemeIstegi istek, BeslemeCevabi cevap, CancellationToken iptal)
    {
        var sorunlu = new Dictionary<string, List<(int Plaka, string Sebep)>>(StringComparer.OrdinalIgnoreCase);

        if (sifirlananIlBekletme > 0)
        {
            await using SqlCommand oku = new(@"
WITH il AS (
    SELECT g.secimKod, g.plaka,
           c.acilanSandik AS onceki, g.acilanSandik AS yeni,
           CASE WHEN g.acilanSandik < c.acilanSandik
                THEN CAST(c.acilanSandik - g.acilanSandik AS BIGINT) ELSE 0 END AS sandikDusus
      FROM #Gelen g
      JOIN dbo.IlSonucu c ON c.secimKod = g.secimKod AND c.plaka = g.plaka
), oyIl AS (
    SELECT g.secimKod, g.plaka,
           SUM(CAST(c.oy AS BIGINT))                                                  AS mevcut,
           SUM(CASE WHEN g.oy < c.oy THEN CAST(c.oy - g.oy AS BIGINT) ELSE 0 END)     AS oyDusus
      FROM #GelenOy g
      JOIN dbo.Oy c ON c.secimKod = g.secimKod AND c.plaka = g.plaka AND c.kod = g.kod
     GROUP BY g.secimKod, g.plaka
), st AS (
    SELECT secimKod, SUM(CAST(onceki AS BIGINT)) AS mevcut FROM il GROUP BY secimKod
), ot AS (
    SELECT secimKod, SUM(mevcut) AS mevcut FROM oyIl GROUP BY secimKod
)
SELECT il.secimKod, il.plaka, il.onceki, il.yeni,
       CASE WHEN il.onceki > 0 AND il.yeni = 0 THEN 1 ELSE 0 END                               AS sifir,
       CASE WHEN st.mevcut > 0 AND il.sandikDusus * 100.0 > st.mevcut * @yuzde THEN 1 ELSE 0 END AS sandikBuyuk,
       ISNULL(o.oyDusus, 0)                                                                    AS oyDusus
  FROM il
  JOIN st ON st.secimKod = il.secimKod
  LEFT JOIN oyIl o ON o.secimKod = il.secimKod AND o.plaka = il.plaka
  LEFT JOIN ot   ON ot.secimKod = il.secimKod
 WHERE (il.onceki > 0 AND il.yeni = 0)
    OR (st.mevcut > 0 AND il.sandikDusus * 100.0 > st.mevcut * @yuzde)
    OR (ot.mevcut > 0 AND ISNULL(o.oyDusus, 0) * 100.0 > ot.mevcut * @yuzde)
 ORDER BY il.secimKod, il.plaka;", cn, tx);

            oku.Parameters.AddWithValue("@yuzde", cokusYuzde);

            await using SqlDataReader r = await oku.ExecuteReaderAsync(iptal);

            while (await r.ReadAsync(iptal))
            {
                string secim = r.GetString(0);
                int onceki = r.GetInt32(2);
                int yeni = r.GetInt32(3);

                string sebep =
                    r.GetInt32(4) == 1 ? $"açılan sandık {onceki} -> 0"
                  : r.GetInt32(5) == 1 ? $"açılan sandık {onceki} -> {yeni} (büyük düşüş)"
                  :                      $"oy toplamı {r.GetInt64(6)} düştü (büyük düşüş)";

                if (!sorunlu.TryGetValue(secim, out List<(int, string)>? l)) sorunlu[secim] = l = new();
                l.Add((r.GetInt32(1), sebep));
            }
        }

        foreach (BeslemeSecim secim in istek.Secimler)
        {
            sorunlu.TryGetValue(secim.Kod, out List<(int Plaka, string Sebep)>? iller);

            // Sinirin ustu: il sorunu degil cokus. Satirlar yerinde kalir, red gelir.
            if (iller is null || iller.Count > sifirlananIlBekletme)
            {
                nabiz.ApiBekletilenler(secim.Kod, Array.Empty<(int, string)>());
                continue;
            }

            foreach ((int plaka, string sebep) in iller)
            {
                await using (SqlCommand sil = new(@"
DELETE FROM #GelenOy WHERE secimKod = @secim AND plaka = @plaka;
DELETE FROM #Gelen   WHERE secimKod = @secim AND plaka = @plaka;", cn, tx))
                {
                    sil.Parameters.AddWithValue("@secim", secim.Kod);
                    sil.Parameters.AddWithValue("@plaka", plaka);
                    await sil.ExecuteNonQueryAsync(iptal);
                }

                string d = $"{secim.Kod}/{plaka}: {sebep}";

                cevap.Uyarilar.Add("IL BEKLETILDI " + d);
                log.LogWarning("IL BEKLETILDI (yazilmadi, son saglam haliyle kaliyor): {Il}", d);
            }

            nabiz.ApiBekletilenler(secim.Kod,
                iller.Select(i => (i.Plaka, i.Sebep + ", il bekletiliyor")).ToList());
        }
    }

    /// <summary>
    /// Toplu cokus: duzeltme sayilamayacak kadar buyuk dusus. Secim bazinda
    /// bakiliyor; sebep metni doner, yoksa null.
    ///
    /// Dususler NET degil tek tek toplaniyor: bir ilde dusus baska ilde
    /// artisla ortulmesin.
    /// </summary>
    private async Task<string?> CokusVarMiAsync(SqlConnection cn, SqlTransaction tx, CancellationToken iptal)
    {
        await using SqlCommand komut = new(@"
WITH s AS (
    SELECT g.secimKod,
           SUM(CAST(c.acilanSandik AS BIGINT))                                           AS mevcut,
           SUM(CASE WHEN g.acilanSandik < c.acilanSandik
                    THEN CAST(c.acilanSandik - g.acilanSandik AS BIGINT) ELSE 0 END)     AS dusus,
           SUM(CASE WHEN c.acilanSandik > 0 AND g.acilanSandik = 0 THEN 1 ELSE 0 END)    AS sifirlanan
      FROM #Gelen g
      JOIN dbo.IlSonucu c ON c.secimKod = g.secimKod AND c.plaka = g.plaka
     GROUP BY g.secimKod
), o AS (
    SELECT g.secimKod,
           SUM(c.oy)                                                AS mevcut,
           SUM(CASE WHEN g.oy < c.oy THEN c.oy - g.oy ELSE 0 END)   AS dusus
      FROM #GelenOy g
      JOIN dbo.Oy c ON c.secimKod = g.secimKod AND c.plaka = g.plaka AND c.kod = g.kod
     GROUP BY g.secimKod
)
SELECT TOP 1 sebep FROM (
    SELECT 1 AS oncelik, CONCAT(secimKod, ': ', sifirlanan,
           ' ilde acilan sandik sifira indi (cokus, reddedildi)') AS sebep
      FROM s WHERE sifirlanan >= @sifirIl
    UNION ALL
    SELECT 2, CONCAT(secimKod, ': acilan sandik toplami ', dusus, ' / ', mevcut,
           ' dustu (cokus, reddedildi)')
      FROM s WHERE mevcut > 0 AND dusus * 100.0 > mevcut * @yuzde
    UNION ALL
    SELECT 3, CONCAT(secimKod, ': oy toplami ', dusus, ' / ', mevcut,
           ' dustu (cokus, reddedildi)')
      FROM o WHERE mevcut > 0 AND dusus * 100.0 > mevcut * @yuzde
) x
ORDER BY oncelik;", cn, tx);

        komut.Parameters.AddWithValue("@sifirIl", cokusSifirlananIl);
        komut.Parameters.AddWithValue("@yuzde", cokusYuzde);

        object? sonuc = await komut.ExecuteScalarAsync(iptal);
        return sonuc is null || sonuc is DBNull ? null : sonuc.ToString();
    }

    /// <summary>
    /// Kabul edilen dususleri uyari olarak yazar: operator "rakam neden
    /// dustu" diye sordugunda cevap besleme gecmisinde ve log'da olsun.
    /// </summary>
    private async Task DuzeltmeleriTopla(SqlConnection cn, SqlTransaction tx,
        BeslemeCevabi cevap, CancellationToken iptal)
    {
        await using SqlCommand komut = new(@"
SELECT CONCAT(g.secimKod, '/', g.plaka, ': acilan sandik ', c.acilanSandik, ' -> ', g.acilanSandik)
  FROM #Gelen g
  JOIN dbo.IlSonucu c ON c.secimKod = g.secimKod AND c.plaka = g.plaka
 WHERE g.acilanSandik < c.acilanSandik
UNION ALL
SELECT CONCAT(g.secimKod, '/', g.plaka, '/', g.kod, ': oy ', c.oy, ' -> ', g.oy)
  FROM #GelenOy g
  JOIN dbo.Oy c ON c.secimKod = g.secimKod AND c.plaka = g.plaka AND c.kod = g.kod
 WHERE g.oy < c.oy
   AND NOT EXISTS (SELECT 1 FROM #Kaldirilan k
                    WHERE k.secimKod = g.secimKod AND k.plaka = g.plaka AND k.kod = g.kod);", cn, tx);

        List<string> dususler = new();

        await using (SqlDataReader r = await komut.ExecuteReaderAsync(iptal))
            while (await r.ReadAsync(iptal))
                dususler.Add(r.GetString(0));

        if (dususler.Count == 0) return;

        foreach (string d in dususler.Take(10))
        {
            cevap.Uyarilar.Add("DUZELTME " + d);
            log.LogWarning("DUZELTME kabul edildi: {Dusus}", d);
        }

        if (dususler.Count > 10)
        {
            cevap.Uyarilar.Add($"DUZELTME ... toplam {dususler.Count} dusus");
            log.LogWarning("DUZELTME: toplam {Adet} dusus, ilk 10'u yazildi", dususler.Count);
        }
    }

    private static async Task UyarilariTopla(SqlConnection cn, SqlTransaction tx,
        BeslemeCevabi cevap, CancellationToken iptal)
    {
        await using SqlCommand komut = new(@"
SELECT DISTINCT TOP 20 g.secimKod, g.kod
  FROM #GelenOy g
 WHERE NOT EXISTS (SELECT 1 FROM dbo.Parti   p WHERE p.kod = g.kod)
   AND NOT EXISTS (SELECT 1 FROM dbo.Aday    a WHERE a.kod = g.kod)
   AND NOT EXISTS (SELECT 1 FROM dbo.Secenek s WHERE s.kod = g.kod);", cn, tx);

        await using SqlDataReader r = await komut.ExecuteReaderAsync(iptal);

        while (await r.ReadAsync(iptal))
            cevap.Uyarilar.Add($"tanimsiz kalem atlandi: {r.GetString(0)}/{r.GetString(1)}");
    }

    // --------------------------------------------------------- uygulama

    private const string SQL_ILSONUC_MERGE = @"
MERGE dbo.IlSonucu AS h
USING #Gelen AS g
   ON h.secimKod = g.secimKod AND h.plaka = g.plaka
 WHEN MATCHED THEN UPDATE SET
        h.toplamSandik = g.toplamSandik,
        h.acilanSandik = g.acilanSandik,
        h.secmenSayisi = g.secmenSayisi,
        h.gecersizOy   = g.gecersizOy,
        h.guncelleme   = SYSDATETIME()
 WHEN NOT MATCHED BY TARGET THEN
      INSERT (secimKod, plaka, toplamSandik, acilanSandik, secmenSayisi, gecersizOy, guncelleme)
      VALUES (g.secimKod, g.plaka, g.toplamSandik, g.acilanSandik, g.secmenSayisi, g.gecersizOy, SYSDATETIME());";

    /* Tanimsiz kalemler yazilmiyor (uyari olarak bildirildi).
       Gelmeyene burada DOKUNULMUYOR: ajans bir partiyi o turda gondermediyse
       kayitli degeri silmek yerine yerinde birakiyoruz - eksik gonderim
       ekranda o partiyi sifirlamamali. Gonderimin eksiksiz oldugu kanitlanan
       illerde kaynakta kalmayan kalem KaldirilanSatirlariEkleAsync ile pakete
       "0 oy" olarak eklenir ve buradan sifirlanir. */
    private const string SQL_OY_MERGE = @"
MERGE dbo.Oy AS h
USING (SELECT g.* FROM #GelenOy g
        WHERE EXISTS (SELECT 1 FROM dbo.Parti   p WHERE p.kod = g.kod)
           OR EXISTS (SELECT 1 FROM dbo.Aday    a WHERE a.kod = g.kod)
           OR EXISTS (SELECT 1 FROM dbo.Secenek s WHERE s.kod = g.kod)) AS g
   ON h.secimKod = g.secimKod AND h.plaka = g.plaka AND h.kod = g.kod
 WHEN MATCHED THEN UPDATE SET h.oy = g.oy
 WHEN NOT MATCHED BY TARGET THEN
      INSERT (secimKod, plaka, kod, oy) VALUES (g.secimKod, g.plaka, g.kod, g.oy);";

    /* Kaynagin yazdigi milletvekili sayilari. Uygulanan (bekletilmeyen) her
       ilin eski satirlari silinip paketteki yazilir: paket vekil tasimiyorsa
       (XML kaynagi) il bos kalir ve API kendi hesabina doner - eski oylara
       ait vekil sayisi yeni oylarla yan yana durmaz.
       Tablo sql/07_kaynak_vekil.sql ile gelir; yoksa hicbir sey yapilmaz. */
    private const string SQL_VEKIL = @"
IF OBJECT_ID('dbo.KaynakVekil') IS NOT NULL
BEGIN
    DELETE k
      FROM dbo.KaynakVekil k
     WHERE EXISTS (SELECT 1 FROM #Gelen g WHERE g.secimKod = k.secimKod AND g.plaka = k.plaka);

    INSERT dbo.KaynakVekil (secimKod, plaka, kod, vekil)
    SELECT g.secimKod, g.plaka, g.kod, g.vekil
      FROM #GelenOy g
     WHERE g.vekil > 0
       AND EXISTS (SELECT 1 FROM #Gelen i WHERE i.secimKod = g.secimKod AND i.plaka = g.plaka);
END";

    /// <summary>
    /// Kaynakta artik OLMAYAN kalemleri pakete "0 oy" olarak ekler.
    ///
    /// Oy MERGE'u gelmeyen satira dokunmuyor (eksik gonderim ekranda partiyi
    /// sifirlamasin diye). Ama ajans bir duzeltmede partinin satirini tamamen
    /// kaldirirsa eski oyu bizde kalir; gecerli oy kayitli oylarin toplami
    /// oldugu icin ilin ve Turkiye'nin oranlari kayar.
    ///
    /// Ikisini ayiran sey paketin kendi icinde: gelen oylarin toplami ilin
    /// gecerli oyuna BIREBIR esitse o il icin gonderim eksiksizdir, pakette
    /// olmayan kalem gercekten yoktur. Toplam tutmuyorsa (gumruk gibi bilinen
    /// istisnalar, yarim gonderim) hicbir seye dokunulmaz, eski kural gecerli.
    ///
    /// Satir dogrudan sifirlanmiyor, pakete ekleniyor: boylece kaldirilan bir
    /// satir da "0 olarak gonderilmis" bir satirla AYNI dusus kontrollerinden
    /// gecer. Ajans buyuk bir partinin satirini yanlislikla silerse il
    /// bekletilir, yaygin ise paket reddedilir.
    ///
    /// Yalnizca SQL kaynaginda: orada okunan hep kaynagin o anki halidir.
    /// </summary>
    private static async Task KaldirilanSatirlariEkleAsync(SqlConnection cn, SqlTransaction tx,
        CancellationToken iptal)
    {
        await Calistir(cn, tx, @"
INSERT #Kaldirilan (secimKod, plaka, kod, oy)
SELECT h.secimKod, h.plaka, h.kod, h.oy
  FROM dbo.Oy h
  JOIN #Gelen g ON g.secimKod = h.secimKod AND g.plaka = h.plaka
  JOIN (SELECT secimKod, plaka, SUM(oy) AS toplam
          FROM #GelenOy GROUP BY secimKod, plaka) o
    ON o.secimKod = g.secimKod AND o.plaka = g.plaka
 WHERE g.gecerliOy > 0 AND o.toplam = g.gecerliOy
   AND h.oy <> 0
   AND NOT EXISTS (SELECT 1 FROM #GelenOy x
                    WHERE x.secimKod = h.secimKod AND x.plaka = h.plaka AND x.kod = h.kod);

INSERT #GelenOy (secimKod, plaka, kod, oy)
SELECT secimKod, plaka, kod, 0 FROM #Kaldirilan;", iptal);
    }

    /// <summary>
    /// Uygulanan (bekletilmeyen) illerde sifirlanan kalemleri uyari olarak yazar.
    /// </summary>
    private async Task KaldirilanlariBildirAsync(SqlConnection cn, SqlTransaction tx,
        BeslemeCevabi cevap, CancellationToken iptal)
    {
        await using SqlCommand komut = new(@"
SELECT CONCAT(k.secimKod, '/', k.plaka, '/', k.kod, ': oy ', k.oy, ' -> 0')
  FROM #Kaldirilan k
 WHERE EXISTS (SELECT 1 FROM #Gelen g WHERE g.secimKod = k.secimKod AND g.plaka = k.plaka)
 ORDER BY k.secimKod, k.plaka, k.kod;", cn, tx);

        List<string> silinen = new();

        await using (SqlDataReader r = await komut.ExecuteReaderAsync(iptal))
            while (await r.ReadAsync(iptal))
                silinen.Add(r.GetString(0));

        if (silinen.Count == 0) return;

        foreach (string d in silinen.Take(10))
        {
            cevap.Uyarilar.Add("SATIR KALDIRILDI " + d);
            log.LogWarning("SATIR KALDIRILDI (kaynakta artik yok, sifirlandi): {Satir}", d);
        }

        if (silinen.Count > 10)
        {
            cevap.Uyarilar.Add($"SATIR KALDIRILDI ... toplam {silinen.Count} satir");
            log.LogWarning("SATIR KALDIRILDI: toplam {Adet} satir, ilk 10'u yazildi", silinen.Count);
        }
    }

    // ----------------------------------------------------------- yardim

    private static async Task<int> Calistir(SqlConnection cn, SqlTransaction tx,
        string sql, CancellationToken iptal)
    {
        await using SqlCommand komut = new(sql, cn, tx) { CommandTimeout = 120 };
        return await komut.ExecuteNonQueryAsync(iptal);
    }

    private static async Task<string?> TekDegerAsync(SqlConnection cn, SqlTransaction tx,
        string sql, CancellationToken iptal)
    {
        await using SqlCommand komut = new(sql, cn, tx);
        object? sonuc = await komut.ExecuteScalarAsync(iptal);

        return sonuc is null || sonuc is DBNull ? null : sonuc.ToString();
    }

    private static async Task<int> SurumOkuAsync(SqlConnection cn, SqlTransaction tx, CancellationToken iptal)
    {
        await using SqlCommand komut = new("SELECT surum FROM dbo.VeriSurum WHERE id = 1;", cn, tx);
        object? sonuc = await komut.ExecuteScalarAsync(iptal);

        return sonuc is int s ? s : 0;
    }

    private static async Task BaskilamayiKaldirAsync(SqlConnection cn, CancellationToken iptal)
    {
        try
        {
            await using SqlCommand komut = new(
                "EXEC sys.sp_set_session_context @key = N'surum_baskila', @value = 0;", cn);

            await komut.ExecuteNonQueryAsync(iptal);
        }
        catch
        {
            // Baglanti zaten kopmussa bayrak da onunla gidiyor.
        }
    }

    /// <summary>
    /// Gecmise yaziyor - kabul da red de.
    ///
    /// AYRI BAGLANTI kullaniliyor: red durumunda ana transaction geri
    /// alindi, ayni transaction icinde yazilsaydi red kaydi da silinirdi.
    /// Halbuki "ajans veri gonderiyor ama ekran degismiyor" durumunun tek
    /// aciklamasi bu kayit olur.
    /// </summary>
    private async Task GecmiseYazAsync(BeslemeIstegi istek, BeslemeCevabi cevap, CancellationToken iptal)
    {
        try
        {
            await using SqlConnection cn = new(baglanti);
            await cn.OpenAsync(iptal);

            await using SqlCommand komut = new(@"
INSERT INTO dbo.BeslemeGecmis(kaynak, dosya, sira, kabul, ilSayisi, oySatiri, aciklama)
VALUES(@kaynak, @dosya, @sira, @kabul, @il, @oy, @aciklama);", cn);

            StringBuilder aciklama = new(cevap.Aciklama);

            foreach (string uyari in cevap.Uyarilar)
            {
                if (aciklama.Length > 400) break;
                aciklama.Append(" | ").Append(uyari);
            }

            komut.Parameters.AddWithValue("@kaynak", istek.Kaynak);
            komut.Parameters.AddWithValue("@dosya", (object?)istek.Dosya ?? DBNull.Value);
            komut.Parameters.AddWithValue("@sira", istek.Sira);
            komut.Parameters.AddWithValue("@kabul", cevap.Kabul);
            komut.Parameters.AddWithValue("@il", cevap.IlSayisi);
            komut.Parameters.AddWithValue("@oy", cevap.OySatiri);
            komut.Parameters.AddWithValue("@aciklama",
                aciklama.Length > 500 ? aciklama.ToString(0, 500) : aciklama.ToString());

            await komut.ExecuteNonQueryAsync(iptal);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Besleme gecmisi yazilamadi.");
        }
    }

    /// <summary>
    /// Secimlerin sayaclarini sifirlar: acilan sandik 0, gecersiz oy 0,
    /// butun oylar 0.
    ///
    /// TOPLAM SANDIK VE SECMEN SAYISI KALIR. Onlar geceden once bilinen
    /// degerler; sayilacak olan sey degil, sayimin paydasi. Silinselerdi
    /// ekran gece boyunca "acilan sandik %0 / 0" gosterirdi.
    ///
    /// Tek transaction, tek surum artisi - sifirlama da yarim gorunmemeli.
    /// </summary>
    public async Task<BeslemeCevabi> SifirlaAsync(List<string> secimler, CancellationToken iptal)
    {
        BeslemeCevabi cevap = new();

        await using SqlConnection cn = new(baglanti);
        await cn.OpenAsync(iptal);

        await using SqlTransaction tx = (SqlTransaction)await cn.BeginTransactionAsync(iptal);

        bool baskilandi = false;

        try
        {
            await Calistir(cn, tx, "EXEC dbo.sp_BeslemeBaslat;", iptal);
            baskilandi = true;

            // Secim kodlari parametreli gecirilyor; string birlestirme ile
            // SQL kurmak enjeksiyona acik olurdu.
            string liste = string.Join(",", secimler.Select((_, i) => $"@s{i}"));

            await using (SqlCommand sonuc = new(
                $@"UPDATE dbo.IlSonucu
                      SET acilanSandik = 0, gecersizOy = 0, guncelleme = SYSDATETIME()
                    WHERE secimKod IN ({liste});", cn, tx))
            {
                for (int i = 0; i < secimler.Count; i++)
                    sonuc.Parameters.AddWithValue($"@s{i}", secimler[i]);

                cevap.IlSayisi = await sonuc.ExecuteNonQueryAsync(iptal);
            }

            await using (SqlCommand oy = new(
                $"UPDATE dbo.Oy SET oy = 0 WHERE secimKod IN ({liste});", cn, tx))
            {
                for (int i = 0; i < secimler.Count; i++)
                    oy.Parameters.AddWithValue($"@s{i}", secimler[i]);

                cevap.OySatiri = await oy.ExecuteNonQueryAsync(iptal);
            }

            await using (SqlCommand vekil = new(
                $@"IF OBJECT_ID('dbo.KaynakVekil') IS NOT NULL
                       DELETE FROM dbo.KaynakVekil WHERE secimKod IN ({liste});", cn, tx))
            {
                for (int i = 0; i < secimler.Count; i++)
                    vekil.Parameters.AddWithValue($"@s{i}", secimler[i]);

                await vekil.ExecuteNonQueryAsync(iptal);
            }

            await using (SqlCommand bitir = new("dbo.sp_BeslemeBitir", cn, tx)
                         { CommandType = CommandType.StoredProcedure })
            {
                bitir.Parameters.AddWithValue("@aciklama",
                    "sifirlama: " + string.Join(", ", secimler));

                await bitir.ExecuteNonQueryAsync(iptal);
            }

            baskilandi = false;

            cevap.Surum = await SurumOkuAsync(cn, tx, iptal);
            cevap.Kabul = true;
            cevap.Aciklama = $"{cevap.IlSayisi} il satiri / {cevap.OySatiri} oy satiri sifirlandi";

            await tx.CommitAsync(iptal);

            // Sayaclar sifirdan basliyor: bekletilen il uyarisi asili kalmasin.
            foreach (string secim in secimler) nabiz.SecimSerbest(secim);

            log.LogWarning("SAYACLAR SIFIRLANDI: {Secimler} - {Il} il, {Oy} oy satiri, surum {Surum}",
                string.Join(", ", secimler), cevap.IlSayisi, cevap.OySatiri, cevap.Surum);
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(iptal); } catch { }

            log.LogError(ex, "Sifirlama basarisiz.");

            cevap.Kabul = false;
            cevap.Aciklama = "Veritabani hatasi: " + ex.Message;
        }
        finally
        {
            if (baskilandi) await BaskilamayiKaldirAsync(cn, iptal);
        }

        await GecmiseYazAsync(new BeslemeIstegi
        {
            Kaynak = "SIFIRLAMA",
            Dosya = string.Join(", ", secimler)
        }, cevap, iptal);

        return cevap;
    }

    /// <summary> Saglik ekrani icin: son besleme denemeleri. </summary>
    public async Task<List<BeslemeGecmisSatiri>> GecmisAsync(int adet, CancellationToken iptal)
    {
        List<BeslemeGecmisSatiri> sonuc = new();

        await using SqlConnection cn = new(baglanti);
        await cn.OpenAsync(iptal);

        await using SqlCommand komut = new(@"
SELECT TOP (@adet) zaman, kaynak, dosya, sira, kabul, ilSayisi, oySatiri, aciklama
  FROM dbo.BeslemeGecmis ORDER BY id DESC;", cn);

        komut.Parameters.AddWithValue("@adet", adet);

        await using SqlDataReader r = await komut.ExecuteReaderAsync(iptal);

        while (await r.ReadAsync(iptal))
            sonuc.Add(new BeslemeGecmisSatiri
            {
                Zaman    = r.GetDateTime(0),
                Kaynak   = r.GetString(1),
                Dosya    = r.IsDBNull(2) ? null : r.GetString(2),
                Sira     = r.GetInt64(3),
                Kabul    = r.GetBoolean(4),
                IlSayisi = r.GetInt32(5),
                OySatiri = r.GetInt32(6),
                Aciklama = r.IsDBNull(7) ? "" : r.GetString(7)
            });

        return sonuc;
    }
}

public sealed class BeslemeGecmisSatiri
{
    public DateTime Zaman { get; set; }
    public string Kaynak { get; set; } = "";
    public string? Dosya { get; set; }
    public long Sira { get; set; }
    public bool Kabul { get; set; }
    public int IlSayisi { get; set; }
    public int OySatiri { get; set; }
    public string Aciklama { get; set; } = "";
}
