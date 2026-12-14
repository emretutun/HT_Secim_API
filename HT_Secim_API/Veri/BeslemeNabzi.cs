using HT_Secim_API.Model;

namespace HT_Secim_API.Veri;

/// <summary>
/// Besleme servisinin son nabzi: karantinadaki iller ve guncellenemeyen
/// secimler. Bellekte duruyor; API yeniden baslarsa besleme bir sonraki
/// turda (20 sn) yeniden bildiriyor.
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

    public BeslemeNabzi(IConfiguration yapilandirma)
    {
        gosterSaniye = (int)(60 * yapilandirma.GetValue("HtSecim:SorunGosterDakika", 2.0));
        sessizSaniye = (int)(60 * yapilandirma.GetValue("HtSecim:BeslemeSessizDakika", 2.0));
    }

    public void Kaydet(NabizIstegi istek)
    {
        lock (kilit)
        {
            son = istek;
            sonZaman = DateTime.Now;
        }
    }

    /// <summary>
    /// Ekranda gosterilecek durum. Hic nabiz gelmediyse (besleme SQL
    /// modunda degil ya da API yeni basladi) uyari yok: bilinmeyen bir
    /// durum icin alarm calmak operatoru alistirir.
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
        if (n is null) return d;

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

        return d;
    }

    private static string Sure(int saniye)
        => saniye < 120 ? $"{saniye} saniyedir" : $"{saniye / 60} dakikadır";
}
