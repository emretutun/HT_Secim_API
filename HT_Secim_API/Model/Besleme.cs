using System.ComponentModel.DataAnnotations;

namespace HT_Secim_API.Model;

/// <summary>
/// Besleme servisinin gonderdigi TAM ANLIK GORUNTU.
///
/// Fark degil tam goruntu: tek bir kayip paket butun geceyi bozar ve
/// kimse fark etmez. Tam goruntude her istek kendi basina dogru.
///
/// YALNIZCA HAM SAYI tasinir. Yuzde, TURKIYE satiri ve milletvekili
/// dagilimi burada YOK - hepsini API hesapliyor. Tek yerde hesaplanmasi,
/// ekranin altiyla ustunun birbiriyle celismesini imkansiz kiliyor.
/// </summary>
public sealed class BeslemeIstegi
{
    /// <summary> Ajans adi: ANKA, AA, PROVA... Gunluge yaziliyor. </summary>
    [Required, MaxLength(64)]
    public string Kaynak { get; set; } = "";

    /// <summary> Dosyanin ajansta uretildigi an. </summary>
    public DateTime? Uretim { get; set; }

    /// <summary> Ardisik dosya numarasi; eski dosyayi yakalamak icin. </summary>
    public long Sira { get; set; }

    /// <summary> Kaynak dosyanin adi. Yalnizca gunluk icin. </summary>
    [MaxLength(200)]
    public string? Dosya { get; set; }

    [Required]
    public List<BeslemeSecim> Secimler { get; set; } = new();
}

public sealed class BeslemeSecim
{
    [Required, MaxLength(32)]
    public string Kod { get; set; } = "";

    [Required]
    public List<BeslemeIl> Iller { get; set; } = new();
}

public sealed class BeslemeIl
{
    public int Plaka { get; set; }

    public int ToplamSandik { get; set; }
    public int AcilanSandik { get; set; }

    public long SecmenSayisi { get; set; }
    public long GecersizOy { get; set; }

    /// <summary>
    /// Ajansin bildirdigi gecerli oy.
    ///
    /// VERITABANINA YAZILMIYOR: gecerli oy, oy satirlarinin toplami
    /// olarak hesaplaniyor. Burada yalnizca DOGRULAMA icin duruyor -
    /// oylarin toplami bundan buyukse dosyada bir tutarsizlik var
    /// demektir ve dosya reddediliyor.
    /// </summary>
    public long GecerliOy { get; set; }

    [Required]
    public List<BeslemeOy> Oylar { get; set; } = new();
}

public sealed class BeslemeOy
{
    [Required, MaxLength(32)]
    public string Kod { get; set; } = "";

    public long Sayi { get; set; }

    /// <summary>
    /// Kaynagin yazdigi kazanilan milletvekili sayisi. null: kaynak vermiyor,
    /// API D'Hondt ile kendisi hesaplar.
    /// </summary>
    [Range(0, 1000)]
    public int? Vekil { get; set; }
}

/// <summary>
/// Sayaclari sifirlama istegi.
///
/// Gece baslamadan once sayaclar sifirlanir: acilan sandik 0, butun
/// oylar 0. Toplam sandik ve secmen sayisi KALIR - onlar geceden once
/// bilinen degerler, sayilacak olan sey degil.
///
/// Prova icin de gerekli ama asil kullanim yeri gercek secim gecesidir.
/// </summary>
public sealed class SifirlamaIstegi
{
    /// <summary> Sifirlanacak secim kodlari. Bos ise hicbir sey yapilmaz. </summary>
    [Required]
    public List<string> Secimler { get; set; } = new();

    /// <summary>
    /// Kazara calistirilmasin diye: tam olarak "SIFIRLA" yazilmali.
    ///
    /// Bu uc butun bir secimin sayimini siliyor. Yanlislikla atilan bir
    /// istekle yayindaki sonuclarin sifirlanmasi kabul edilemez.
    /// </summary>
    [Required]
    public string Onay { get; set; } = "";
}

/// <summary> Besleme isteginin sonucu. </summary>
public sealed class BeslemeCevabi
{
    public bool Kabul { get; set; }

    /// <summary> Kabul edildiyse yeni surum numarasi. </summary>
    public int Surum { get; set; }

    public int IlSayisi { get; set; }
    public int OySatiri { get; set; }

    /// <summary> Reddedildiyse sebep; kabul edildiyse ozet. </summary>
    public string Aciklama { get; set; } = "";

    /// <summary>
    /// Dosyayi reddettirmeyen ama operatorun gormesi gereken durumlar:
    /// tanimsiz parti kodu, ani siçrama, eksik il.
    /// </summary>
    public List<string> Uyarilar { get; set; } = new();
}

/// <summary>
/// Besleme servisinin her turun sonunda gonderdigi durum.
/// Sureler saniye: iki makinenin saati farkli olabilir.
/// </summary>
public sealed class NabizIstegi
{
    [MaxLength(64)]
    public string Kaynak { get; set; } = "";

    /// <summary> Beslemenin okuma araligi (sn). Sessizlik esigi buna gore. </summary>
    public int Aralik { get; set; } = 20;

    public List<NabizSecim> Secimler { get; set; } = new();
}

public sealed class NabizSecim
{
    [MaxLength(32)]
    public string Kod { get; set; } = "";

    /// <summary> Secimin tamami neden guncellenemiyor. Sorun yoksa null. </summary>
    [MaxLength(500)]
    public string? TurSorunu { get; set; }
    public int TurSorunuSaniye { get; set; }

    /// <summary> Bu tur gonderilmeyen, son saglam haliyle bekleyen iller. </summary>
    public List<NabizIl> Karantina { get; set; } = new();
}

public sealed class NabizIl
{
    public int Plaka { get; set; }

    [MaxLength(200)]
    public string Sebep { get; set; } = "";
    public int Saniye { get; set; }
}

/// <summary>
/// Kaynak veritabanindaki tanimlar: eslesme dosyasindaki her secimin
/// katilan partileri (CB'de adaylari) ve ittifaklari. Besleme
/// "--tanim-aktar" ile gonderiyor.
/// </summary>
public sealed class TanimAktarIstegi
{
    /// <summary> true: hicbir sey yazilmaz, yalnizca ne degisecegi doner. </summary>
    public bool Dene { get; set; } = true;

    public List<TanimSecim> Secimler { get; set; } = new();
}

public sealed class TanimSecim
{
    [MaxLength(32)] public string Kod { get; set; } = "";

    /// <summary> MV: Partiler parti, CB: Partiler aday. </summary>
    [MaxLength(8)]  public string Tip { get; set; } = "";

    /// <summary>
    /// Partinin GENEL ittifaki (Parti.ittifakKod) bu secimden kurulsun mu;
    /// besleme yalnizca en yeni guncel MV secimine true veriyor. Secim
    /// bazindaki uyelik her MV icin ayrica yazilir.
    /// </summary>
    public bool UyelikKaynagi { get; set; }

    public List<TanimParti> Partiler { get; set; } = new();
    public List<TanimIttifak> Ittifaklar { get; set; } = new();
}

public sealed class TanimIttifak
{
    public int KaynakId { get; set; }
    [MaxLength(128)] public string Ad { get; set; } = "";
    [MaxLength(64)]  public string KisaEn { get; set; } = "";
    [MaxLength(32)]  public string? Renk { get; set; }

    /// <summary> Uye partilerin kaynak id'leri (Partiler listesinde olmali). </summary>
    public List<int> Uyeler { get; set; } = new();
}

public sealed class TanimParti
{
    public int KaynakId { get; set; }
    [MaxLength(64)]  public string KisaAd { get; set; } = "";
    [MaxLength(128)] public string Ad { get; set; } = "";
    [MaxLength(32)]  public string? Renk { get; set; }

    /// <summary> eslesme dosyasindaki bizim kod; yoksa ya da DIGER ise null. </summary>
    [MaxLength(32)]  public string? Kod { get; set; }
}

public sealed class TanimAktarCevabi
{
    /// <summary> Degisiklikler veritabanina yazildi mi (deneme modunda hep false). </summary>
    public bool Uygulandi { get; set; }
    public int Surum { get; set; }

    /// <summary> Yapilan ya da (denemede) yapilacak degisiklikler. </summary>
    public List<string> Degisiklikler { get; set; } = new();

    /// <summary> Dikkat isteyen ama yazilmayan seyler (ornegin tanimsiz secim). </summary>
    public List<string> Uyarilar { get; set; } = new();

    /// <summary> eslesme dosyasinda DIGER'den kendi koduna alinmasi GEREKEN satirlar (ittifak uyeleri). </summary>
    public List<string> EslesmeGerekli { get; set; } = new();

    /// <summary> Istenirse ayri gosterilebilecek partiler (bugun DIGER'e gidiyor). </summary>
    public List<string> EslesmeIstege { get; set; } = new();

    public string Aciklama { get; set; } = "";
}
