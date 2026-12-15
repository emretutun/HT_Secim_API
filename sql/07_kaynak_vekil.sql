/* =====================================================================
   KAYNAGIN YAZDIGI MILLETVEKILI SAYILARI

   API vekilleri il bazinda D'Hondt ile hesapliyor. Resmi dagitim ise secim
   bolgesi bazinda (Istanbul 3, Ankara 3, Izmir 2, Bursa 2) ve yurt disi
   oylari da hesaba giriyor; il toplamindan hesaplaninca birkac sandalye
   sasiyor (2023: AKP 264, resmi 268).

   Kaynak veritabani (parti_oy.kazanilan_adet) dogru rakami zaten yaziyor.
   Besleme onu oy satiriyla birlikte gonderir, API buraya yazar ve bir ilin
   satirlari o ilin kotasini TAM tutuyorsa kendi hesabi yerine bunu kullanir.

   Oy tablosuna sutun eklenmedi: API bu tablo yokken de calissin (betik
   henuz calistirilmamis makinede eskisi gibi hesaplar).

   Yalnizca vekil > 0 satirlar tutulur. Besleme her pakette ilin satirlarini
   silip yeniden yazar; elle il duzeltmesi ve sifirlama o ilin satirlarini
   siler.

   Tekrar calistirilabilir; var olani bozmaz.
   ===================================================================== */

USE HT_SECIM;
GO

IF OBJECT_ID('dbo.KaynakVekil') IS NULL
CREATE TABLE dbo.KaynakVekil
(
    secimKod NVARCHAR(32) NOT NULL,
    plaka    INT          NOT NULL,
    kod      NVARCHAR(32) NOT NULL,
    vekil    INT          NOT NULL,

    CONSTRAINT PK_KaynakVekil PRIMARY KEY (secimKod, plaka, kod),
    CONSTRAINT FK_KaynakVekil_Secim FOREIGN KEY (secimKod) REFERENCES dbo.Secim(kod) ON DELETE CASCADE,
    CONSTRAINT CK_KaynakVekil_Vekil CHECK (vekil > 0)
);
GO
