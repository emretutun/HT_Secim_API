using HT_Secim_API.Model;
using HT_Secim_API.Veri;
using Microsoft.AspNetCore.Mvc;

namespace HT_Secim_API.Controllers;

/// <summary>
/// Reji uygulamasinin kullandigi sistem uclari.
///
/// Akis:
///   1. Uygulama 25 saniyede bir /api/v1/surum'u sorar (birkac yuz bayt).
///   2. Numara degistiyse /api/v1/veri'yi ceker (~200 KB).
/// Boylece veri degismedigi surece ag uzerinde neredeyse hic trafik olmuyor.
/// </summary>
[ApiController]
[Route("api/v1")]
public sealed class VeriController : ControllerBase
{
    private readonly VeriDeposu depo;
    private readonly BeslemeNabzi nabiz;
    private readonly int bayatDakika;

    public VeriController(VeriDeposu depo, BeslemeNabzi nabiz, IConfiguration yapilandirma)
    {
        this.depo = depo;
        this.nabiz = nabiz;

        // Veri bu kadar dakikadir degismiyorsa besleme durmus olabilir.
        bayatDakika = yapilandirma.GetValue("HtSecim:BayatDakika", 10);

        // Sayimi SUREN bir secim bu kadar dakikadir degismiyorsa ekranlara
        // uyari gider. 0 = kapali.
        durgunDakika = yapilandirma.GetValue("HtSecim:KaynakDurgunDakika", 15);
    }

    private readonly int durgunDakika;

    /// <summary>
    /// Bir secimde vekiller KISMEN kaynaktan geliyorsa, kalan illerdeki sayi
    /// API'nin tahmini (il bazinda D'Hondt) ve ajansin rakamindan sasabilir.
    /// Operator bunu ajans rakami sanmasin diye hangi iller oldugu yazilir.
    ///
    /// Hic kaynak rakami olmayan secimde (HESAP) uyari yok: o kurulumun
    /// bilinen hali (tablo yok, XML kaynagi, ajans vekil yazmiyor).
    /// </summary>
    private static void VekilKaynaginiEkle(SecimVerisi v, BeslemeDurumu durum, Dictionary<int, string> adlar)
    {
        foreach (Secim s in v.Secimler)
        {
            if (s.VekilKaynagi != "KARISIK" || s.VekilHesapIlleri.Count == 0) continue;

            IEnumerable<string> ilk = s.VekilHesapIlleri.Take(4)
                .Select(p => adlar.TryGetValue(p, out string? ad) && ad.Length > 0 ? ad : "plaka " + p);

            string fazla = s.VekilHesapIlleri.Count > 4 ? $" ve {s.VekilHesapIlleri.Count - 4} il daha" : "";

            durum.Uyarilar.Add($"{s.Kod}: {s.VekilHesapIlleri.Count} ilde milletvekili sayısı ajanstan değil, " +
                               $"API hesabı ({string.Join(", ", ilk)}{fazla})");
        }
    }

    private static readonly System.Globalization.CultureInfo Turkce = new("tr-TR");

    /// <summary>
    /// Kaynak erisilebilir ama yeni sonuc yazmiyorsa besleme "degisiklik yok"
    /// der, nabiz da surer: hicbir uyari cikmaz ve ekranlar eski rakamla
    /// "veri guncel" gosterir. Burada sayimi suren (sandiklarin bir kismi
    /// acilmis, hepsi degil) secimlerin son degisiklik zamanina bakiliyor.
    ///
    /// Sayim baslamadiysa ya da bittiyse verinin degismemesi normaldir,
    /// uyari verilmez. "Bitti" olcutu sandiklarin %99'u: kesin sonuclarda
    /// bile birkac sandik acilmamis kalir (2018: 180.543 / 180.556), tam
    /// %100 beklenseydi gecmis secimler surekli uyari uretirdi.
    /// </summary>
    private void DurganlariEkle(SecimVerisi v, BeslemeDurumu durum)
    {
        if (durgunDakika <= 0) return;

        foreach (Secim s in v.Secimler)
        {
            IlSonucu? ulke = s.Sonuclar.FirstOrDefault(x => x.Plaka == Hesap.TURKIYE);

            if (ulke is null || ulke.Guncelleme == default) continue;
            if (ulke.AcilanSandikAdet <= 0) continue;
            if ((long)ulke.AcilanSandikAdet * 100 >= (long)ulke.ToplamSandik * 99) continue;

            int dakika = (int)(DateTime.Now - ulke.Guncelleme).TotalMinutes;
            if (dakika < durgunDakika) continue;

            string sure = dakika < 120 ? dakika + " dk" : (dakika / 60) + " saat";
            string acik = (ulke.AcilanSandik / 100.0).ToString("0.0", Turkce);

            durum.Uyarilar.Add($"{s.Kod}: son değişiklik {sure} önce (sandıkların %{acik}'i açık) - " +
                               "kaynak yeni sonuç yazmıyor olabilir");
        }
    }

    /// <summary>
    /// Servis ayakta mi, elindeki veri ne durumda.
    /// Izleme sistemi ve reji gostergesi bunu okuyor.
    /// </summary>
    [HttpGet("saglik")]
    [Produces("application/json")]
    public async Task<ActionResult<Saglik>> SaglikDurumu(CancellationToken iptal)
    {
        SecimVerisi? v = null;
        int surum = 0;

        try
        {
            v = await depo.VeriAsync(iptal);
            surum = (await depo.VeriJsonAsync(iptal)).surum;
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new Saglik
            {
                Durum = "veri-yok",
                Hata  = ex.Message,
                Uyari = "API hic veri okuyamadi; veritabani baglantisini kontrol et."
            });
        }

        int yas = depo.VeriZamani == DateTime.MinValue
            ? -1
            : (int)Math.Round((DateTime.Now - depo.VeriZamani).TotalMinutes);

        bool bayat = depo.SonHata is not null;

        var s = new Saglik
        {
            Durum            = bayat ? "veritabani-yok" : (yas > bayatDakika ? "bayat" : "calisiyor"),
            Surum            = surum,
            Guncelleme       = depo.VeriZamani,
            VeriYasiDakika   = yas,
            SonBasariliOkuma = depo.SonBasariliOkuma,
            Bayat            = bayat,
            Hata             = depo.SonHata,
            SecimSayisi      = v.Secimler.Count,
            IlSayisi         = v.Iller.Count
        };

        if (bayat)
            s.Uyari = "Veritabanina ulasilamiyor, veri onbellekten servis ediliyor.";
        else if (yas > bayatDakika)
            s.Uyari = $"Veri {yas} dakikadir degismedi; besleme durmus olabilir.";

        return s;
    }

    /// <summary> Verinin surum numarasi ve son degisiklik zamani. </summary>
    [HttpGet("surum")]
    [Produces("application/json")]
    public async Task<ActionResult<SurumBilgisi>> Surum(CancellationToken iptal)
    {
        // Onbellek uzerinden gidiyor: veritabani dususe bile son bilinen
        // surum donuyor, reji uygulamasi bosluga dusmuyor.
        SecimVerisi v = await depo.VeriAsync(iptal);

        Dictionary<int, string> adlar = v.Iller
            .GroupBy(i => i.Plaka)
            .ToDictionary(g => g.Key, g => g.First().Ad ?? "");

        BeslemeDurumu besleme = nabiz.Durum(p => adlar.TryGetValue(p, out string? ad) && ad.Length > 0
                                                 ? ad : "plaka " + p);
        DurganlariEkle(v, besleme);
        VekilKaynaginiEkle(v, besleme, adlar);

        // Veritabani yokken API son okudugu veriyi vermeye devam eder; surum
        // degismedigi icin ekranlar "veri guncel" derdi. Uyarilarin BASINA.
        if (depo.SonHata is not null)
            besleme.Uyarilar.Insert(0, "API veritabanına ulaşamıyor - ekrandaki veri " +
                (depo.SonBasariliOkuma == default ? "eski" : depo.SonBasariliOkuma.ToString("HH:mm") + " itibarıyla") +
                ", yeni sonuçlar gelmiyor");

        return new SurumBilgisi
        {
            Surum      = (await depo.VeriJsonAsync(iptal)).surum,
            Guncelleme = depo.VeriZamani,
            Aciklama   = depo.SonHata is null ? null : "onbellekten (veritabani yok)",

            // Surumu DEGISTIRMIYOR: reji surum numarasina bakip veri cekiyor,
            // uyarilar ayri alanda.
            Besleme    = besleme
        };
    }

    /// <summary>
    /// Butun secim verisi tek pakette.
    ///
    /// Reji uygulamasi bunu kullaniyor: bir sahnede 20-30 deger var ve
    /// hepsinin ayni ana ait olmasi gerekiyor. Tek tek cekilirse aralarinda
    /// veri degisip ekranda yarisi eski bir tablo olusabilir.
    ///
    /// Cevap onbellekten hazir metin olarak donuyor. ETag da veriliyor:
    /// istemci If-None-Match gonderirse ve surum degismediyse 304 aliyor.
    /// </summary>
    [HttpGet("veri")]
    [Produces("application/json")]
    public async Task<IActionResult> Veri(CancellationToken iptal)
    {
        (int surum, string json) = await depo.VeriJsonAsync(iptal);

        string etag = "\"v" + surum + "\"";

        if (Request.Headers.IfNoneMatch.ToString() == etag)
            return StatusCode(StatusCodes.Status304NotModified);

        Response.Headers.ETag = etag;
        Response.Headers["X-Veri-Surum"] = surum.ToString();

        // Veritabanina ulasilamiyorsa istemci bunu bilsin.
        if (depo.SonHata is not null) Response.Headers["X-Veri-Bayat"] = "1";

        return Content(json, "application/json; charset=utf-8");
    }
}
