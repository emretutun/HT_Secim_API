using System.Globalization;
using System.Text;
using HT_Secim_API.Model;
using Microsoft.Data.SqlClient;

namespace HT_Secim_API.Veri;

/// <summary>
/// Kaynak veritabanindan gelen tanimlari bizim veritabanina yazar.
///
/// Gelenler (eslesme dosyasindaki her secim icin):
///   MV  : secime katilan BUTUN partiler ve ittifaklar
///   CB  : adaylar
///
/// KORUNANLAR: var olan parti / aday / ittifakin adi, rengi, Viz sahne ve
/// resim yollari, harita / meclis renkleri hic degismez - onlar TV'ye ozel,
/// elle hazirlaniyor. Bizde olmayan parti / aday / ittifak kod, ad ve
/// renkle eklenir; gorsel alanlari bos kalir, sonra elle doldurulur.
///
/// DEGISEN TEK MEVCUT ALAN Parti.ittifakKod: genel uyelik "uyelik kaynagi"
/// secimin (en yeni MV) ittifaklarina gore kurulur; uye olmayan partinin
/// ittifaki bosaltilir.
///
/// SECIM BAZINDA UYELIK (SecimIttifakKaynak / SecimIttifak, 06_secim_ittifak.sql):
/// her MV seciminin kendi ittifaklari ayrica yazilir - 2018 Millet'te Saadet
/// var, 2015'te ittifak yok. API o secimi bununla hesaplar. Tablolar yoksa
/// uyari verilir, gerisi eskisi gibi calisir.
///
/// Secim satiri (Secim tablosu) OLUSTURULMAZ: baraj, sira gibi kaynakta
/// olmayan bilgiler istiyor. Bizde tanimsiz secim uyari olarak doner.
///
/// Varsayilan DENEME: hicbir sey yazilmaz. Uygulamada tek transaction,
/// tek surum artisi. Ayni veriyle tekrar cagirmak bir sey degistirmez.
/// </summary>
public sealed class TanimDeposu
{
    private readonly string baglanti;
    private readonly ILogger<TanimDeposu> log;

    public TanimDeposu(IConfiguration yapilandirma, ILogger<TanimDeposu> log)
    {
        this.log = log;
        baglanti = yapilandirma.GetConnectionString("HtSecim")
                   ?? throw new InvalidOperationException("ConnectionStrings:HtSecim tanimli degil.");
    }

    private sealed record Kayit(string Kod, string Ad, string? Ek, bool Toplu);
    private sealed record Yeni(string Kod, string Ad, string? Ek);

    public async Task<TanimAktarCevabi> AktarAsync(TanimAktarIstegi istek, CancellationToken iptal)
    {
        TanimAktarCevabi cevap = new();

        await using SqlConnection cn = new(baglanti);
        await cn.OpenAsync(iptal);

        List<Kayit> ittifaklar = await OkuAsync(cn, "SELECT kod, ad, NULL, CAST(0 AS bit) FROM dbo.Ittifak;", iptal);
        List<Kayit> partiler   = await OkuAsync(cn, "SELECT kod, ad, ittifakKod, toplu FROM dbo.Parti;", iptal);
        List<Kayit> adaylar    = await OkuAsync(cn, "SELECT kod, ad, tamAd, CAST(0 AS bit) FROM dbo.Aday;", iptal);
        List<Kayit> secenekler = await OkuAsync(cn, "SELECT kod, ad, NULL, CAST(0 AS bit) FROM dbo.Secenek;", iptal);
        List<Kayit> secimler   = await OkuAsync(cn, "SELECT kod, ad, NULL, CAST(0 AS bit) FROM dbo.Secim;", iptal);

        // Secim bazinda uyelik: secimKod -> (parti -> ittifak). Kaynak satiri
        // olup uyesi olmayan secimde sozluk bos; hic satiri olmayan secim yok.
        bool secimBazliVar = await TabloVarAsync(cn, iptal);
        Dictionary<string, Dictionary<string, string>> mevcutSecimUyelik = new(StringComparer.OrdinalIgnoreCase);

        if (secimBazliVar)
        {
            foreach (Kayit k in await OkuAsync(cn,
                         "SELECT k.secimKod, ISNULL(s.partiKod, N''), s.ittifakKod, CAST(0 AS bit) " +
                         "FROM dbo.SecimIttifakKaynak k LEFT JOIN dbo.SecimIttifak s ON s.secimKod = k.secimKod;", iptal))
            {
                if (!mevcutSecimUyelik.TryGetValue(k.Kod, out var d))
                    mevcutSecimUyelik[k.Kod] = d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (k.Ad.Length > 0 && k.Ek is not null) d[k.Ad] = k.Ek;
            }
        }

        HashSet<string> ittifakKodlari = Kodlar(ittifaklar);

        // Parti, aday ve secenek kodlari ayni oy kalemi alaninda: yeni kod
        // hicbiriyle cakismamali.
        HashSet<string> kalemKodlari = Kodlar(partiler);
        kalemKodlari.UnionWith(Kodlar(adaylar));
        kalemKodlari.UnionWith(Kodlar(secenekler));

        HashSet<string> partiKodlari   = Kodlar(partiler);
        HashSet<string> adayKodlari    = Kodlar(adaylar);
        HashSet<string> secenekKodlari = Kodlar(secenekler);
        HashSet<string> secimKodlari   = Kodlar(secimler);

        List<Yeni> yeniIttifak = new(), yeniParti = new(), yeniAday = new();

        Dictionary<string, string> hedef = new(StringComparer.OrdinalIgnoreCase);   // parti -> ittifak

        // Ayni kaynak kimligi her secimde ayni parti / aday: bir kez
        // bulunur ya da eklenir (Demokrat Parti 2015'te de 2018'de de var).
        Dictionary<int, string> kaynaktanParti = new(), kaynaktanAday = new(), kaynaktanIttifak = new();
        bool uyelikVar = false;

        // Her MV seciminin kendi uyeligi: secimKod -> (parti -> ittifak)
        Dictionary<string, Dictionary<string, string>> secimUyelik = new(StringComparer.OrdinalIgnoreCase);

        foreach (TanimSecim secim in istek.Secimler)
        {
            if (!secimKodlari.Contains(secim.Kod))
            {
                cevap.Uyarilar.Add($"SECIM {secim.Kod} bizde tanimli degil - once API'de tanimlanmali " +
                                   "(ad, tip, yil, sira, baraj). Bu secim atlandi.");
                continue;
            }

            bool cb = secim.Tip.Equals("CB", StringComparison.OrdinalIgnoreCase);

            HashSet<int> ittifakUyeleri = secim.Ittifaklar.SelectMany(i => i.Uyeler).ToHashSet();
            Dictionary<int, string> yerelKod = new();   // kaynak id -> bizim kod

            foreach (TanimParti p in secim.Partiler)
            {
                if (p.Kod is not null && secenekKodlari.Contains(p.Kod)) continue;   // EVET / HAYIR

                Dictionary<int, string> onceki = cb ? kaynaktanAday : kaynaktanParti;

                if (!onceki.TryGetValue(p.KaynakId, out string? kod))
                {
                    kod = cb
                        ? AdayBul(p, adaylar, adayKodlari) ?? EkleAday(p, kalemKodlari, adayKodlari, yeniAday, cevap)
                        : PartiBul(p, partiler, partiKodlari) ?? EkleParti(p, kalemKodlari, partiKodlari, yeniParti, cevap);

                    onceki[p.KaynakId] = kod;
                }

                yerelKod[p.KaynakId] = kod;

                if (string.Equals(p.Kod, kod, StringComparison.OrdinalIgnoreCase)) continue;

                // CB'de eslesmeyen aday turu durdurur; MV'de ittifak uyesi
                // DIGER'e giderse ittifak toplami eksik kalir. Uyelik yalnizca
                // "uyelik kaynagi" secimden alindigi icin gerekli olan onun uyeleri.
                string satir = $"PARTI = {p.KaynakId} = {kod}    // {secim.Kod}: {AsciiBuyuk(p.Ad)}";
                bool gerekli = cb || (secim.UyelikKaynagi && ittifakUyeleri.Contains(p.KaynakId));

                Ekle(gerekli ? cevap.EslesmeGerekli : cevap.EslesmeIstege, satir);
            }

            if (cb) continue;

            // Her MV secimi kendi uyeligini alir (ittifaksiz secimde bos).
            Dictionary<string, string> buSecim = new(StringComparer.OrdinalIgnoreCase);
            secimUyelik[secim.Kod] = buSecim;

            if (secim.UyelikKaynagi) uyelikVar = true;

            foreach (TanimIttifak it in secim.Ittifaklar)
            {
                if (!kaynaktanIttifak.TryGetValue(it.KaynakId, out string? itKod))
                {
                    itKod = IttifakBul(it, ittifaklar, ittifakKodlari)
                            ?? EkleIttifak(it, ittifakKodlari, yeniIttifak, cevap);
                    kaynaktanIttifak[it.KaynakId] = itKod;
                }

                foreach (int uye in it.Uyeler)
                {
                    if (yerelKod.TryGetValue(uye, out string? pk))
                    {
                        buSecim[pk] = itKod;
                        if (secim.UyelikKaynagi) hedef[pk] = itKod;
                    }
                    else cevap.Uyarilar.Add($"{secim.Kod}: {it.Ad} uyesi parti {uye} secimin parti listesinde yok");
                }
            }
        }

        // --- secim bazinda uyelik farklari
        List<string> secimUyelikYaz = new();

        if (secimUyelik.Count > 0 && !secimBazliVar)
        {
            cevap.Uyarilar.Add("SecimIttifak tablolari yok (sql/06_secim_ittifak.sql calistirilmamis): " +
                               "secim bazinda ittifak uyeligi yazilmadi, gecmis secimler genel uyelikle hesaplanir.");
        }
        else
        {
            foreach (var (secimKod, olmali) in secimUyelik)
            {
                Dictionary<string, string>? simdi = mevcutSecimUyelik.GetValueOrDefault(secimKod);

                bool ayni = simdi is not null && simdi.Count == olmali.Count &&
                            olmali.All(kv => simdi.TryGetValue(kv.Key, out string? v) &&
                                             string.Equals(v, kv.Value, StringComparison.OrdinalIgnoreCase));
                if (ayni) continue;

                secimUyelikYaz.Add(secimKod);
                cevap.Degisiklikler.Add($"SECIM {secimKod} ittifaklari (secim bazinda): {UyelikMetni(olmali)}" +
                                        (simdi is null ? "" : $"  [onceki: {UyelikMetni(simdi)}]"));
            }
        }

        // --- uyelik farklari: yalnizca Parti.ittifakKod
        List<(string Parti, string? Ittifak)> uyelik = new();

        if (uyelikVar)
        {
            foreach (Kayit p in partiler.Where(p => !p.Toplu))
            {
                string? olmali = hedef.GetValueOrDefault(p.Kod);
                if (string.Equals(p.Ek ?? "", olmali ?? "", StringComparison.OrdinalIgnoreCase)) continue;

                uyelik.Add((p.Kod, olmali));
                cevap.Degisiklikler.Add($"PARTI {p.Kod}: ittifak {p.Ek ?? "(yok)"} -> {olmali ?? "(yok)"}");
            }

            foreach (Yeni y in yeniParti)
                if (hedef.TryGetValue(y.Kod, out string? itt)) uyelik.Add((y.Kod, itt));
        }

        if (cevap.Degisiklikler.Count == 0)
        {
            cevap.Aciklama = "Degisiklik yok, tanimlar zaten kaynakla ayni";
            return cevap;
        }

        if (istek.Dene)
        {
            cevap.Aciklama = $"DENEME - {cevap.Degisiklikler.Count} degisiklik yapilacak, hicbir sey yazilmadi";
            return cevap;
        }

        // --- uygula: tek transaction, tek surum artisi
        await using SqlTransaction tx = (SqlTransaction)await cn.BeginTransactionAsync(iptal);
        bool baskilandi = false;

        try
        {
            await Calistir(cn, tx, "EXEC dbo.sp_BeslemeBaslat;", null, iptal);
            baskilandi = true;

            foreach (Yeni i in yeniIttifak)
                await Calistir(cn, tx, "INSERT INTO dbo.Ittifak(kod, ad, renk) VALUES(@kod, @ad, @renk);",
                    new() { ["@kod"] = i.Kod, ["@ad"] = i.Ad, ["@renk"] = (object?)i.Ek ?? DBNull.Value }, iptal);

            foreach (Yeni p in yeniParti)
                await Calistir(cn, tx, "INSERT INTO dbo.Parti(kod, ad, renk) VALUES(@kod, @ad, @renk);",
                    new() { ["@kod"] = p.Kod, ["@ad"] = p.Ad, ["@renk"] = (object?)p.Ek ?? DBNull.Value }, iptal);

            foreach (Yeni a in yeniAday)
                await Calistir(cn, tx, "INSERT INTO dbo.Aday(kod, ad, tamAd) VALUES(@kod, @ad, @tamAd);",
                    new() { ["@kod"] = a.Kod, ["@ad"] = a.Ad, ["@tamAd"] = (object?)a.Ek ?? DBNull.Value }, iptal);

            foreach (var u in uyelik)
                await Calistir(cn, tx, "UPDATE dbo.Parti SET ittifakKod = @itt WHERE kod = @kod;",
                    new() { ["@kod"] = u.Parti, ["@itt"] = (object?)u.Ittifak ?? DBNull.Value }, iptal);

            // Secim bazinda uyelik: o secimin satirlari bastan yazilir
            // (kaynak satiri silinince uyeleri de cascade ile gider).
            foreach (string secimKod in secimUyelikYaz)
            {
                await Calistir(cn, tx, "DELETE FROM dbo.SecimIttifakKaynak WHERE secimKod = @s;",
                    new() { ["@s"] = secimKod }, iptal);

                await Calistir(cn, tx, "INSERT INTO dbo.SecimIttifakKaynak(secimKod) VALUES(@s);",
                    new() { ["@s"] = secimKod }, iptal);

                foreach (var (parti, itt) in secimUyelik[secimKod])
                    await Calistir(cn, tx,
                        "INSERT INTO dbo.SecimIttifak(secimKod, partiKod, ittifakKod) VALUES(@s, @p, @i);",
                        new() { ["@s"] = secimKod, ["@p"] = parti, ["@i"] = itt }, iptal);
            }

            await Calistir(cn, tx, "EXEC dbo.sp_BeslemeBitir @aciklama;",
                new() { ["@aciklama"] = "tanim aktarimi" }, iptal);
            baskilandi = false;

            await using (SqlCommand s = new("SELECT surum FROM dbo.VeriSurum WHERE id = 1;", cn, tx))
                cevap.Surum = (int)(await s.ExecuteScalarAsync(iptal) ?? 0);

            await tx.CommitAsync(iptal);

            cevap.Uygulandi = true;
            cevap.Aciklama = $"{cevap.Degisiklikler.Count} degisiklik uygulandi, surum {cevap.Surum}";

            foreach (string d in cevap.Degisiklikler) log.LogWarning("TANIM AKTARIMI: {Degisiklik}", d);
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(iptal); } catch { }

            log.LogError(ex, "Tanim aktarimi basarisiz");
            cevap.Uygulandi = false;
            cevap.Aciklama = "Veritabani hatasi, hicbir sey yazilmadi: " + ex.Message;
        }
        finally
        {
            if (baskilandi)
            {
                try
                {
                    await using SqlCommand k = new(
                        "EXEC sys.sp_set_session_context @key = N'surum_baskila', @value = 0;", cn);
                    await k.ExecuteNonQueryAsync(iptal);
                }
                catch { }
            }
        }

        return cevap;
    }

    // ------------------------------------------------------- eslestirme

    /// <summary> Once eslesme kodu, sonra ad (kisa ya da uzun), sonra kisa addan uretilen kod. </summary>
    private static string? PartiBul(TanimParti p, List<Kayit> partiler, HashSet<string> kodlar)
    {
        if (p.Kod is not null && kodlar.Contains(p.Kod)) return Gercek(p.Kod, partiler);

        string kisa = Norm(p.KisaAd), uzun = Norm(p.Ad);

        Kayit? k = partiler.FirstOrDefault(y => !y.Toplu && (Norm(y.Ad) == kisa || Norm(y.Ad) == uzun));
        if (k is not null) return k.Kod;

        string uretilen = KodUret(p.KisaAd);
        return partiler.FirstOrDefault(y => !y.Toplu && y.Kod.Equals(uretilen, StringComparison.OrdinalIgnoreCase))?.Kod;
    }

    private static string? AdayBul(TanimParti p, List<Kayit> adaylar, HashSet<string> kodlar)
    {
        if (p.Kod is not null && kodlar.Contains(p.Kod)) return Gercek(p.Kod, adaylar);

        string kisa = Norm(p.KisaAd), uzun = Norm(p.Ad);

        return adaylar.FirstOrDefault(a =>
            Norm(a.Ek) == uzun || Norm(a.Ek) == kisa || Norm(a.Ad) == kisa)?.Kod;
    }

    private static string? IttifakBul(TanimIttifak it, List<Kayit> ittifaklar, HashSet<string> kodlar)
    {
        string? kod = ittifaklar.FirstOrDefault(i => Norm(i.Ad) == Norm(it.Ad))?.Kod;
        if (kod is not null) return kod;

        string uretilen = KodUret(EkiAt(it.KisaEn.Length > 0 ? it.KisaEn : it.Ad));
        return kodlar.FirstOrDefault(k => k.Equals(uretilen, StringComparison.OrdinalIgnoreCase));
    }

    private static string EkleParti(TanimParti p, HashSet<string> kalem, HashSet<string> partiKod,
        List<Yeni> yeniler, TanimAktarCevabi cevap)
    {
        string kod = Benzersiz(KodUret(p.KisaAd), kalem);
        partiKod.Add(kod);

        yeniler.Add(new Yeni(kod, Kisalt(AsciiBuyuk(p.KisaAd), 128), Renk(p.Renk)));
        cevap.Degisiklikler.Add($"YENI PARTI {kod} \"{AsciiBuyuk(p.KisaAd)}\" ({AsciiBuyuk(p.Ad)}, kaynak {p.KaynakId}, gorselleri bos)");
        return kod;
    }

    /// <summary>
    /// Yeni aday: kod bas harflerden (RECEP TAYYIP ERDOGAN -> RTE); bas harfler
    /// baska bir kodla cakisirsa soyadi (DOGU PERINCEK -> DP dolu -> PERINCEK).
    /// Ad soyadi.
    /// </summary>
    private static string EkleAday(TanimParti p, HashSet<string> kalem, HashSet<string> adayKod,
        List<Yeni> yeniler, TanimAktarCevabi cevap)
    {
        string tamAd = AsciiBuyuk(p.Ad.Length > 0 ? p.Ad : p.KisaAd);
        string[] kelimeler = tamAd.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        string ad = kelimeler.Length > 0 ? kelimeler[^1] : tamAd;

        string basHarf = KodUret(string.Concat(kelimeler.Select(k => k[0])));
        string kod = Benzersiz(kalem.Contains(basHarf) ? KodUret(ad) : basHarf, kalem);
        adayKod.Add(kod);

        yeniler.Add(new Yeni(kod, Kisalt(ad, 128), Kisalt(tamAd, 128)));
        cevap.Degisiklikler.Add($"YENI ADAY {kod} \"{tamAd}\" (kaynak {p.KaynakId}, gorselleri bos)");
        return kod;
    }

    private static string EkleIttifak(TanimIttifak it, HashSet<string> kodlar, List<Yeni> yeniler, TanimAktarCevabi cevap)
    {
        string kod = Benzersiz(KodUret(EkiAt(it.KisaEn.Length > 0 ? it.KisaEn : it.Ad)), kodlar);
        string ad = AsciiBuyuk(it.Ad);

        yeniler.Add(new Yeni(kod, Kisalt(ad, 128), Renk(it.Renk)));
        cevap.Degisiklikler.Add($"YENI ITTIFAK {kod} \"{ad}\" (gorselleri bos)");
        return kod;
    }

    // ----------------------------------------------------------- yardim

    private static HashSet<string> Kodlar(List<Kayit> l) =>
        l.Select(x => x.Kod).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary> Buyuk / kucuk harf farkiyla gelen kodun veritabanindaki yazimi. </summary>
    private static string Gercek(string kod, List<Kayit> l) =>
        l.FirstOrDefault(x => x.Kod.Equals(kod, StringComparison.OrdinalIgnoreCase))?.Kod ?? kod;

    private static void Ekle(List<string> l, string s)
    {
        if (!l.Contains(s)) l.Add(s);
    }

    /// <summary> "CUMHUR = AKP, MHP; MILLET = CHP, IYI" ya da "(ittifak yok)". </summary>
    private static string UyelikMetni(Dictionary<string, string> uyelik)
    {
        if (uyelik.Count == 0) return "(ittifak yok)";

        return string.Join("; ", uyelik
            .GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key + " = " + string.Join(", ", g.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal))));
    }

    private static async Task<bool> TabloVarAsync(SqlConnection cn, CancellationToken iptal)
    {
        await using SqlCommand k = new(
            "SELECT CASE WHEN OBJECT_ID('dbo.SecimIttifakKaynak') IS NOT NULL " +
            "AND OBJECT_ID('dbo.SecimIttifak') IS NOT NULL THEN 1 ELSE 0 END;", cn);
        return (int)(await k.ExecuteScalarAsync(iptal) ?? 0) == 1;
    }

    private static async Task<List<Kayit>> OkuAsync(SqlConnection cn, string sql, CancellationToken iptal)
    {
        List<Kayit> l = new();
        await using SqlCommand k = new(sql, cn);
        await using SqlDataReader r = await k.ExecuteReaderAsync(iptal);

        while (await r.ReadAsync(iptal))
            l.Add(new Kayit(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetBoolean(3)));

        return l;
    }

    private static async Task Calistir(SqlConnection cn, SqlTransaction tx, string sql,
        Dictionary<string, object>? p, CancellationToken iptal)
    {
        await using SqlCommand k = new(sql, cn, tx);
        if (p is not null) foreach (var kv in p) k.Parameters.AddWithValue(kv.Key, kv.Value);
        await k.ExecuteNonQueryAsync(iptal);
    }

    /// <summary> "CUMHURITTIFAKI" -> "CUMHUR": kaynak kisa adindaki ek atiliyor. </summary>
    private static string EkiAt(string kisa)
    {
        string n = Norm(kisa);
        return n.EndsWith("ITTIFAKI") && n.Length > 8 ? n[..^8] : n;
    }

    /// <summary> Karsilastirma bicimi: Turkce harfler ASCII'ye, buyuk harf, yalnizca harf ve rakam. </summary>
    public static string Norm(string? s)
    {
        StringBuilder sb = new();
        foreach (char c in AsciiBuyuk(s)) if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    /// <summary> Bizdeki ad bicimi: "İYİ Parti" -> "IYI PARTI". </summary>
    public static string AsciiBuyuk(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";

        StringBuilder sb = new();
        foreach (char c in s.Trim())
        {
            sb.Append(c switch
            {
                'ı' or 'İ' or 'i' or 'I' => 'I',
                'ş' or 'Ş' => 'S',
                'ğ' or 'Ğ' => 'G',
                'ü' or 'Ü' => 'U',
                'ö' or 'Ö' => 'O',
                'ç' or 'Ç' => 'C',
                'â' or 'Â' => 'A',
                'î' or 'Î' => 'I',
                'û' or 'Û' => 'U',
                _ => char.ToUpperInvariant(c)
            });
        }

        return sb.ToString();
    }

    private static string KodUret(string kisa)
    {
        string k = Norm(kisa);
        if (k.Length == 0) k = "YENI";
        return Kisalt(k, 32);
    }

    private static string Kisalt(string s, int n) => s.Length > n ? s[..n] : s;

    private static string Benzersiz(string kod, HashSet<string> mevcut)
    {
        string aday = kod;
        for (int i = 2; mevcut.Contains(aday); i++) aday = Kisalt(kod, 30) + i;
        mevcut.Add(aday);
        return aday;
    }

    /// <summary>
    /// Kaynak rengi "178,101,0" ya da "0.910,0.360,0.340" (0-1). Bizde "178;101;0".
    /// Cozulemezse null - yeni kayitta renk bos kalir.
    /// </summary>
    private static string? Renk(string? kaynak)
    {
        if (string.IsNullOrWhiteSpace(kaynak)) return null;

        string[] p = kaynak.Split(',');
        if (p.Length != 3) return null;

        double[] d = new double[3];
        for (int i = 0; i < 3; i++)
            if (!double.TryParse(p[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d[i])) return null;

        bool oran = d.All(x => x <= 1.0) && p.Any(x => x.Contains('.'));

        return string.Join(";", d.Select(x => (int)Math.Round(Math.Clamp(oran ? x * 255 : x, 0, 255))));
    }
}
