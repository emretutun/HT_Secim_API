using HT_Secim_API.Model;

namespace HT_Secim_API.Veri;

/// <summary>
/// Ham oy sayilarindan turetilmis degerleri uretir.
///
/// Veritabani yalnizca "kim kac oy aldi" bilgisini tutuyor. Oran, gecerli oy,
/// TURKIYE satiri ve milletvekili dagilimi burada hesaplaniyor. Boylece
/// "veri kendi icinde tutarsiz" diye bir durum olusamiyor:
///   - il oranlari her zaman tam 10000'e toplanir
///   - TURKIYE satiri her zaman satirlarin toplamidir (bkz. UlkeToplaminaGirer)
///   - il vekilleri her zaman ilin kotasini tutar
/// </summary>
public static class Hesap
{
    /// <summary> Yuzdeler tam sayi olarak x100 tutuluyor: 10000 = %100,00 </summary>
    public const int TAM = 10000;

    /// <summary> TURKIYE satirinin plakasi. </summary>
    public const int TURKIYE = 0;

    public const int YURTDISI = 900;
    public const int GUMRUK   = 901;

    /// <summary> 81 ilden biri mi (yurt disi ve gumruk il degil). </summary>
    public static bool IlMi(int plaka) => plaka >= 1 && plaka <= 81;

    /// <summary>
    /// TURKIYE satirina hangi satirlar girer.
    ///
    /// Resmi ulke geneli sonuc yurt disi (900) ve gumruk (901) sandiklarini
    /// da icerir. Onceden yalnizca 81 il toplaniyordu ve CB / referandum
    /// oranlari resmi sonuctan sasiyordu (2023 CB: Erdogan %49,24 cikiyordu,
    /// resmi %49,52).
    ///
    /// ISTISNA - 2018'den sonraki milletvekili secimleri: 7102 sayili kanunla
    /// yurt disi oylari secim cevrelerine DAGITILIYOR, yani kaynagin il
    /// satirlari bu oylari zaten iceriyor. 900 / 901 de eklenirse iki kez
    /// sayilir (2023 MV: 81 il toplami resmi sonucu tutuyor, AKP %35,63;
    /// eklenince %35,91). O secimlerde yalnizca 81 il toplanir.
    ///
    /// Kaynak verisiyle dogrulandi: CB 2018 / 2023, REF 2017 ve MV 2015
    /// yurt disi DAHIL, MV 2018 / 2023 yurt disi HARIC toplaninca resmi
    /// sonuclari veriyor.
    ///
    /// Milletvekili DAGITIMI her durumda yalnizca 81 ilde yapilir (IlMi).
    /// </summary>
    public static bool UlkeToplaminaGirer(Secim secim, int plaka)
    {
        if (IlMi(plaka)) return true;
        if (plaka != YURTDISI && plaka != GUMRUK) return false;

        return !(secim.Tip == "MV" && secim.Yil >= 2018);
    }

    /// <summary> Yuzde x100 olarak oran. Bolen sifirsa 0. </summary>
    public static int Yuzde(long pay, long payda)
    {
        if (payda <= 0) return 0;

        return (int)Math.Round((double)pay * TAM / payda, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Bir secimin butun satirlarini tamamlar: gecerli oy, oranlar,
    /// TURKIYE satiri ve (milletvekili secimiyse) vekil dagilimi.
    /// </summary>
    public static void Tamamla(Secim secim,
                               IReadOnlyDictionary<int, int> vekilKotasi,
                               IReadOnlyDictionary<string, string> partininIttifaki,
                               IReadOnlySet<string>? topluKalemler = null)
    {
        foreach (IlSonucu satir in secim.Sonuclar)
        {
            satir.GecerliOy = satir.Oylar.Sum(o => o.OySayisi);

            // Veritabani adet tutuyor; ekranda gosterilen yuzdeler burada uretiliyor.
            satir.AcilanSandik = Yuzde(satir.AcilanSandikAdet, satir.ToplamSandik);
            satir.Katilim      = Yuzde(satir.GecerliOy + satir.GecersizOy, satir.SecmenSayisi);

            OranlariYaz(satir);
        }

        IlSonucu ulke = UlkeSatiri(secim);
        secim.Sonuclar.Insert(0, ulke);

        if (secim.Tip == "MV") VekilleriDagit(secim, ulke, vekilKotasi, partininIttifaki, topluKalemler);
    }

    /// <summary>
    /// Oranlari yazar ve toplamin tam 10000 olmasini garanti eder.
    ///
    /// Her kalemi ayri ayri yuvarlarsak toplam 9999 ya da 10001 cikabiliyor.
    /// "En buyuk kalan" yontemi: once asagi yuvarlanir, artan birimler kesirli
    /// kismi en buyuk olanlara dagitilir. Esitlikte kod'a gore siralanir ki
    /// ayni veri her zaman ayni sonucu versin.
    /// </summary>
    private static void OranlariYaz(IlSonucu satir)
    {
        if (satir.GecerliOy <= 0)
        {
            foreach (Oy o in satir.Oylar) o.Oran = 0;
            return;
        }

        var kesirler = new List<(Oy oy, double kesir)>(satir.Oylar.Count);
        int toplam = 0;

        foreach (Oy o in satir.Oylar)
        {
            double tam = (double)o.OySayisi * TAM / satir.GecerliOy;
            int taban = (int)Math.Floor(tam);

            o.Oran = taban;
            toplam += taban;

            kesirler.Add((o, tam - taban));
        }

        int artan = TAM - toplam;
        if (artan <= 0) return;

        foreach (var (oy, _) in kesirler
                     .OrderByDescending(x => x.kesir)
                     .ThenBy(x => x.oy.Kod, StringComparer.Ordinal)
                     .Take(artan))
        {
            oy.Oran++;
        }
    }

    /// <summary>
    /// TURKIYE satiri: UlkeToplaminaGirer'in saydigi satirlarin toplami. Acilan sandik ve katilim oranlari
    /// ise oy agirlikli ortalama - kucuk bir ilin %100'u ile Istanbul'un
    /// %60'i esit agirlikta olmamali.
    /// </summary>
    private static IlSonucu UlkeSatiri(Secim secim)
    {
        var ulke = new IlSonucu { Plaka = TURKIYE };

        var toplamOy = new Dictionary<string, long>(StringComparer.Ordinal);

        foreach (IlSonucu satir in secim.Sonuclar)
        {
            if (!UlkeToplaminaGirer(secim, satir.Plaka)) continue;

            // Ulke satirinin sandik ve katilim oranlari da adetten hesaplaniyor,
            // illerin yuzdelerinin ortalamasi alinmiyor: kucuk bir ilin %100'u
            // ile Istanbul'un %60'i esit agirlikta olmamali.
            ulke.ToplamSandik     += satir.ToplamSandik;
            ulke.AcilanSandikAdet += satir.AcilanSandikAdet;
            ulke.SecmenSayisi     += satir.SecmenSayisi;
            ulke.GecersizOy       += satir.GecersizOy;

            if (satir.Guncelleme > ulke.Guncelleme) ulke.Guncelleme = satir.Guncelleme;

            foreach (Oy o in satir.Oylar)
            {
                toplamOy.TryGetValue(o.Kod, out long onceki);
                toplamOy[o.Kod] = onceki + o.OySayisi;
            }
        }

        // Kalemler oyu cok olandan aza dogru; il satirlari da boyle siralaniyor.
        foreach (string kod in toplamOy.Keys
                     .OrderByDescending(k => toplamOy[k])
                     .ThenBy(k => k, StringComparer.Ordinal))
        {
            ulke.Oylar.Add(new Oy { Kod = kod, OySayisi = toplamOy[kod] });
        }

        ulke.GecerliOy    = ulke.Oylar.Sum(o => o.OySayisi);
        ulke.AcilanSandik = Yuzde(ulke.AcilanSandikAdet, ulke.ToplamSandik);
        ulke.Katilim      = Yuzde(ulke.GecerliOy + ulke.GecersizOy, ulke.SecmenSayisi);

        OranlariYaz(ulke);
        return ulke;
    }

    /// <summary>
    /// Milletvekili dagitimi: baraji gecen kalemler arasinda, her ilde o ilin
    /// kotasi kadar sandalye D'Hondt ile paylastirilir.
    ///
    /// Baraj ULKE GENELINDEKI orana bakar ve secime gore degisir:
    ///   2023 / 2018 -> ittifak toplami %7'yi gecmeli
    ///   2015        -> partinin kendisi %10'u gecmeli (o yil ittifak yoktu)
    /// Kural veritabanindaki Secim satirindan geliyor, kodda sabit degil.
    /// </summary>
    private static void VekilleriDagit(Secim secim, IlSonucu ulke,
                                       IReadOnlyDictionary<int, int> vekilKotasi,
                                       IReadOnlyDictionary<string, string> partininIttifaki,
                                       IReadOnlySet<string>? topluKalemler)
    {
        HashSet<string> girenler = BarajiGecenler(ulke, secim, partininIttifaki);

        // Toplu kalemler ("DIGER") parti degil, kucuk partilerin ve
        // bagimsizlarin toplami: tek liste gibi yarisip vekil alamaz. Gecenin
        // basinda az sandikla baraji gecerse gercek partilerin sandalyesini
        // yerdi.
        if (topluKalemler is not null) girenler.ExceptWith(topluKalemler);

        bool ittifakOnce = IttifakOnceDagitilir(secim);

        var ulkeVekil = new Dictionary<string, int>(StringComparer.Ordinal);

        int kaynaktan = 0, hesapla = 0;

        foreach (IlSonucu satir in secim.Sonuclar)
        {
            if (!IlMi(satir.Plaka)) continue;
            if (!vekilKotasi.TryGetValue(satir.Plaka, out int kota) || kota <= 0) continue;

            // Kaynak (ajans) bu il icin vekil yazdiysa o kullanilir: resmi
            // dagitim secim bolgesi bazinda ve yurt disi oylariyla yapiliyor,
            // il toplamindan hesaplamak birkac sandalye sasiyor. Yazmadiysa
            // (kaynak vermedi, il elle duzeltildi) kendi hesabimiza donulur.
            //
            // Kaynak toplami BIZIM il kotamizla karsilastirilmiyor: kota
            // secimden secime degisiyor (2015'te meclis 550; 2023'te Kocaeli
            // 14, Tunceli 1) ama Il tablosunda tek kota var. Ilk surum kotayi
            // sart kosuyordu ve kaynagin dogru rakamini 2015'te 31 ilde
            // reddedip yanlis kotayla hesapliyordu.
            if (satir.Oylar.Sum(o => o.KaynakVekil ?? 0) > 0)
            {
                foreach (Oy o in satir.Oylar) o.Vekil = o.KaynakVekil ?? 0;
                kaynaktan++;
            }
            else
            {
                if (ittifakOnce) DHondtIttifakOnce(satir, kota, girenler, partininIttifaki);
                else DHondt(satir, kota, girenler);
                hesapla++;
                secim.VekilHesapIlleri.Add(satir.Plaka);
            }

            foreach (Oy o in satir.Oylar)
            {
                ulkeVekil.TryGetValue(o.Kod, out int onceki);
                ulkeVekil[o.Kod] = onceki + o.Vekil;
            }
        }

        foreach (Oy o in ulke.Oylar)
            o.Vekil = ulkeVekil.TryGetValue(o.Kod, out int v) ? v : 0;

        secim.VekilKaynagi = hesapla == 0 && kaynaktan > 0 ? "KAYNAK"
                           : kaynaktan == 0 ? "HESAP"
                           : "KARISIK";
    }

    private static HashSet<string> BarajiGecenler(IlSonucu ulke, Secim secim,
                                                  IReadOnlyDictionary<string, string> partininIttifaki)
    {
        var girenler = new HashSet<string>(StringComparer.Ordinal);

        // Baraj tanimli degilse herkes yarisir.
        if (secim.BarajOran <= 0)
        {
            foreach (Oy o in ulke.Oylar) girenler.Add(o.Kod);
            return girenler;
        }

        bool ittifakUzerinden = secim.BarajTipi == "ITTIFAK";

        // Baraj HAM OY SAYISIYLA olculur, ekranda gosterilen yuvarlanmis
        // oranla degil: %6,996 ekranda %7,00 yazar ama baraji gecmemistir.
        // Ittifakta da uyelerin yuvarlanmis oranlari toplanmaz, oylari
        // toplanir (uc partinin yuvarlamasi 0,01 puan kaydirabilir).
        var ittifakOyu = new Dictionary<string, long>(StringComparer.Ordinal);

        if (ittifakUzerinden)
        {
            foreach (Oy o in ulke.Oylar)
            {
                if (!partininIttifaki.TryGetValue(o.Kod, out string? it) || string.IsNullOrEmpty(it)) continue;

                ittifakOyu.TryGetValue(it, out long onceki);
                ittifakOyu[it] = onceki + o.OySayisi;
            }
        }

        foreach (Oy o in ulke.Oylar)
        {
            long olcut = o.OySayisi;

            if (ittifakUzerinden &&
                partininIttifaki.TryGetValue(o.Kod, out string? it) &&
                !string.IsNullOrEmpty(it))
            {
                olcut = ittifakOyu[it];
            }

            if (BarajiGecti(olcut, ulke.GecerliOy, secim.BarajOran)) girenler.Add(o.Kod);
        }

        return girenler;
    }

    /// <summary>
    /// oy / gecerliOy >= barajOran / 10000, bolme yapmadan (kesir hatasi yok).
    /// </summary>
    public static bool BarajiGecti(long oy, long gecerliOy, int barajOran)
    {
        if (gecerliOy <= 0) return false;

        return oy * TAM >= (long)barajOran * gecerliOy;
    }

    /// <summary>
    /// Klasik D'Hondt: her turda "oy / (kazanilan + 1)" degeri en yuksek olan
    /// kalem bir sandalye alir. Esitlikte oyu, o da esitse kodu belirler -
    /// ayni veri her zaman ayni meclisi versin diye.
    /// </summary>
    private static void DHondt(IlSonucu satir, int sandalye, HashSet<string> girenler)
    {
        foreach (Oy o in satir.Oylar) o.Vekil = 0;

        List<Oy> yarisanlar = satir.Oylar
            .Where(o => girenler.Contains(o.Kod) && o.OySayisi > 0)
            .ToList();

        Dagit(yarisanlar, sandalye);
    }

    /// <summary>
    /// 2022 oncesi kural (7102 sayili kanun, 2018 secimi): ilde sandalyeler
    /// ONCE ittifaklar ve ittifaksiz partiler arasinda D'Hondt ile dagitilir,
    /// SONRA her ittifakin aldigi sandalyeler kendi partileri arasinda yine
    /// D'Hondt ile paylastirilir. 2022 degisikliginden (7393) beri dogrudan
    /// parti bazinda dagitiliyor (2023).
    /// </summary>
    private static bool IttifakOnceDagitilir(Secim secim) =>
        secim.BarajTipi == "ITTIFAK" && secim.Yil > 0 && secim.Yil < 2022;

    private static void DHondtIttifakOnce(IlSonucu satir, int sandalye, HashSet<string> girenler,
                                          IReadOnlyDictionary<string, string> partininIttifaki)
    {
        foreach (Oy o in satir.Oylar) o.Vekil = 0;

        List<Oy> yarisanlar = satir.Oylar
            .Where(o => girenler.Contains(o.Kod) && o.OySayisi > 0)
            .ToList();

        // Birim: ittifak (uyelerinin toplami) ya da ittifaksiz parti.
        var birimUyeleri = new Dictionary<string, List<Oy>>(StringComparer.Ordinal);

        foreach (Oy o in yarisanlar)
        {
            string birim = partininIttifaki.TryGetValue(o.Kod, out string? it) && !string.IsNullOrEmpty(it)
                ? "ITTIFAK:" + it
                : "PARTI:" + o.Kod;

            if (!birimUyeleri.TryGetValue(birim, out List<Oy>? l)) birimUyeleri[birim] = l = new List<Oy>();
            l.Add(o);
        }

        List<Oy> birimler = birimUyeleri
            .Select(kv => new Oy { Kod = kv.Key, OySayisi = kv.Value.Sum(o => o.OySayisi) })
            .ToList();

        Dagit(birimler, sandalye);

        foreach (Oy b in birimler)
        {
            if (b.Vekil == 0) continue;
            Dagit(birimUyeleri[b.Kod], b.Vekil);
        }
    }

    /// <summary> Verilen kalemler arasinda sandalye kadar D'Hondt turu. </summary>
    private static void Dagit(List<Oy> yarisanlar, int sandalye)
    {
        foreach (Oy o in yarisanlar) o.Vekil = 0;

        if (yarisanlar.Count == 0) return;

        for (int s = 0; s < sandalye; s++)
        {
            Oy? enIyi = null;
            double enIyiDeger = -1;

            foreach (Oy o in yarisanlar)
            {
                double deger = (double)o.OySayisi / (o.Vekil + 1);

                if (deger > enIyiDeger || (deger == enIyiDeger && enIyi != null && Onde(o, enIyi)))
                {
                    enIyiDeger = deger;
                    enIyi = o;
                }
            }

            if (enIyi != null) enIyi.Vekil++;
        }
    }

    /// <summary> Esitlik bozucu: once cok oy alan, o da esitse kodu once gelen. </summary>
    private static bool Onde(Oy aday, Oy mevcut)
    {
        if (aday.OySayisi != mevcut.OySayisi) return aday.OySayisi > mevcut.OySayisi;

        return string.CompareOrdinal(aday.Kod, mevcut.Kod) < 0;
    }
}
