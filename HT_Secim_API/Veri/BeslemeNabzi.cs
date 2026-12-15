using System.Text.Json;
using HT_Secim_API.Model;

namespace HT_Secim_API.Veri;

/// <summary>
/// Besleme servisinin son nabzi: karantinadaki iller ve guncellenemeyen
/// secimler. Bellekte duruyor; API yeniden baslarsa besleme bir sonraki
/// turda (20 sn) yeniden bildiriyor. API'nin kendi beklettigi iller ayrica
/// bekletilen.json'a yaziliyor (asagida).
///
/// Neden: veri dakikalarca degismediginde reji "rakamlar sakin" ile
/// "besleme takildi"yi ayirt edemiyordu. Surum cevabina buradan uretilen
/// uyarilar ekleniyor; reji ve C ekrani zaten 25 sn'de bir onu soruyor.
///
/// Kisa sureli sorunlar gosterilmiyor: kaynak bir ili yazarken yakalanmak
/// normal, bir sonraki turda duzeliyor. Uyari ancak SorunGosterDakika'dan
/// uzun suren sorun icin cikiyor.
/// </summary>
public sealed class BeslemeNabzi
{
    private readonly object kilit = new();
    private readonly int gosterSaniye;
    private readonly int sessizSaniye;

    private NabizIstegi? son;
    private DateTime sonZaman;

    private readonly DateTime baslangic = DateTime.Now;
    private readonly bool nabizBekle;

    /// <summary>
    /// API'nin kendisinin beklettigi iller (acilan sandigi sifira inen ya da
    /// buyuk dusus gosteren): (secim, plaka) -> sebep ve ilk goruldugu an.
    /// Besleme bunlari bilmez, o yuzden nabizla gelmez; BeslemeDeposu her
    /// pakette bildirir.
    ///
    /// Besleme degismeyen veriyi yeniden gondermedigi icin bu liste bir sonraki
    /// pakete kadar tazelenmez. Iki sonucu var, ikisi de burada karsilaniyor:
    ///   - API yeniden baslarsa liste kaybolurdu: dosyaya yaziliyor, acilista
    ///     geri okunuyor;
    ///   - operator ili elle duzeltir ya da sayaclari sifirlarsa uyari asili
    ///     kalirdi: IlSerbest / SecimSerbest ile siliniyor.
    /// </summary>
    private readonly Dictionary<(string Secim, int Plaka), (string Sebep, DateTime Ilk)> bekletilen = new();

    private readonly string dosya = Path.Combine(AppContext.BaseDirectory, "bekletilen.json");
    private readonly ILogger<BeslemeNabzi> log;

    private sealed record Kayit(string Secim, int Plaka, string Sebep, DateTime Ilk);

    public BeslemeNabzi(IConfiguration yapilandirma, ILogger<BeslemeNabzi> log)
    {
        this.log = log;

        gosterSaniye = (int)(60 * yapilandirma.GetValue("HtSecim:SorunGosterDakika", 2.0));
        sessizSaniye = (int)(60 * yapilandirma.GetValue("HtSecim:BeslemeSessizDakika", 2.0));
        nabizBekle = yapilandirma.GetValue("HtSecim:NabizBekle", true);

        Yukle();
    }

    private void Yukle()
    {
        try
        {
            if (!File.Exists(dosya)) return;

            List<Kayit>? liste = JsonSerializer.Deserialize<List<Kayit>>(File.ReadAllText(dosya));
            if (liste is null) return;

            foreach (Kayit k in liste)
                if (!string.IsNullOrEmpty(k.Secim))
                    bekletilen[(k.Secim, k.Plaka)] = (k.Sebep ?? "", k.Ilk);

            if (bekletilen.Count > 0)
                log.LogWarning("Onceki calismadan {Adet} bekletilen il okundu", bekletilen.Count);
        }
        catch (Exception ex)
        {
            // Dosya bozuksa uyari listesi bos baslar; bir sonraki paket yeniden kurar.
            log.LogWarning(ex, "bekletilen.json okunamadi, liste bos basliyor");
        }
    }

    /// <summary> Kilit ALTINDA cagrilir. Yazilamazsa yalnizca kalicilik kaybolur. </summary>
    private void Sakla()
    {
        try
        {
            List<Kayit> liste = bekletilen
                .Select(k => new Kayit(k.Key.Secim, k.Key.Plaka, k.Value.Sebep, k.Value.Ilk)).ToList();

            string gecici = dosya + ".tmp";
            File.WriteAllText(gecici, JsonSerializer.Serialize(liste));
            File.Move(gecici, dosya, overwrite: true);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "bekletilen.json yazilamadi");
        }
    }

    /// <summary> Il elle duzeltildi (yonetim paneli): artik bekletilmiyor sayilir. </summary>
    public void IlSerbest(string secimKod, int plaka)
    {
        lock (kilit)
        {
            if (bekletilen.Remove((secimKod, plaka))) Sakla();
        }
    }

    /// <summary> Secimin sayaclari sifirlandi: bekletilen il kalmadi. </summary>
    public void SecimSerbest(string secimKod)
        => ApiBekletilenler(secimKod, Array.Empty<(int, string)>());

    public void Kaydet(NabizIstegi istek)
    {
        lock (kilit)
        {
            son = istek;
            sonZaman = DateTime.Now;
        }
    }

    /// <summary>
    /// Bir secimde API'nin su an beklettigi iller. Liste o secimin tamami:
    /// listede olmayan il serbest kalmis demektir. Ilk gorulme ani korunur.
    /// </summary>
    public void ApiBekletilenler(string secimKod, IReadOnlyCollection<(int Plaka, string Sebep)> iller)
    {
        lock (kilit)
        {
            var kalan = new HashSet<int>(iller.Select(i => i.Plaka));
            bool degisti = false;

            foreach (var anahtar in bekletilen.Keys
                         .Where(k => k.Secim == secimKod && !kalan.Contains(k.Plaka)).ToList())
            {
                bekletilen.Remove(anahtar);
                degisti = true;
            }

            foreach ((int plaka, string sebep) in iller)
            {
                bool vardi = bekletilen.TryGetValue((secimKod, plaka), out var onceki);

                if (!vardi || onceki.Sebep != sebep) degisti = true;

                bekletilen[(secimKod, plaka)] = (sebep, vardi ? onceki.Ilk : DateTime.Now);
            }

            // Cogu pakette liste bos ve degismiyor: diske dokunma.
            if (degisti) Sakla();
        }
    }

    private void BekletilenleriEkle(BeslemeDurumu d, Func<int, string> ilAdi)
    {
        List<((string Secim, int Plaka) Anahtar, (string Sebep, DateTime Ilk) Deger)> uzun;

        lock (kilit)
        {
            uzun = bekletilen
                .Where(k => (DateTime.Now - k.Value.Ilk).TotalSeconds >= gosterSaniye)
                .OrderBy(k => k.Key.Secim, StringComparer.Ordinal).ThenBy(k => k.Key.Plaka)
                .Select(k => (k.Key, k.Value))
                .ToList();
        }

        foreach (var k in uzun.Take(5))
            d.Uyarilar.Add($"{k.Anahtar.Secim} / {ilAdi(k.Anahtar.Plaka)}: " +
                           $"{Sure((int)(DateTime.Now - k.Deger.Ilk).TotalSeconds)} güncellenmiyor - {k.Deger.Sebep}");

        if (uzun.Count > 5)
            d.Uyarilar.Add($"{uzun.Count - 5} il daha bekletiliyor");
    }

    /// <summary>
    /// Ekranda gosterilecek durum. API yeni basladiysa ve henuz nabiz
    /// gelmediyse BeslemeSessizDakika boyunca uyari yok; sonra "hic nabiz
    /// gelmedi" uyarisi cikar. Besleme kullanilmayan kurulumda (elle veri,
    /// XML) HtSecim:NabizBekle = false ile kapatilir.
    /// </summary>
    public BeslemeDurumu Durum(Func<int, string> ilAdi)
    {
        NabizIstegi? n;
        DateTime zaman;

        lock (kilit)
        {
            n = son;
            zaman = sonZaman;
        }

        BeslemeDurumu d = new();

        if (n is null)
        {
            // API acildi ama besleme hic ses vermedi. Kisa sure normal (besleme
            // 20 sn'de bir bildirir); uzarsa besleme calismiyor demektir ve
            // ekranlar "veri guncel" gostermeye devam ederdi.
            int acik = (int)(DateTime.Now - baslangic).TotalSeconds;

            if (nabizBekle && acik > Math.Max(sessizSaniye, 60))
            {
                d.Sessiz = true;
                d.Uyarilar.Add($"BESLEME'den {Sure(acik)} hiç nabız gelmedi - çalışıyor mu?");
            }

            BekletilenleriEkle(d, ilAdi);
            return d;
        }

        int gecen = (int)(DateTime.Now - zaman).TotalSeconds;
        d.SonNabizSaniye = gecen;

        if (gecen > Math.Max(sessizSaniye, 3 * n.Aralik))
        {
            d.Sessiz = true;
            d.Uyarilar.Add($"BESLEME {Sure(gecen)} sessiz - çalışıyor mu?");
            return d;
        }

        foreach (NabizSecim s in n.Secimler)
        {
            if (s.TurSorunu is not null && s.TurSorunuSaniye + gecen >= gosterSaniye)
                d.Uyarilar.Add($"{s.Kod}: {Sure(s.TurSorunuSaniye + gecen)} güncellenmiyor - {s.TurSorunu}");

            List<NabizIl> uzun = s.Karantina.Where(k => k.Saniye + gecen >= gosterSaniye).ToList();

            foreach (NabizIl k in uzun.Take(5))
                d.Uyarilar.Add($"{s.Kod} / {ilAdi(k.Plaka)}: {Sure(k.Saniye + gecen)} güncellenmiyor - {k.Sebep}");

            if (uzun.Count > 5)
                d.Uyarilar.Add($"{s.Kod}: {uzun.Count - 5} il daha güncellenmiyor");
        }

        BekletilenleriEkle(d, ilAdi);

        return d;
    }

    private static string Sure(int saniye)
        => saniye < 120 ? $"{saniye} saniyedir" : $"{saniye / 60} dakikadır";
}
