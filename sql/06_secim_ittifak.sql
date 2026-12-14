/* =====================================================================
   SECIM BAZINDA ITTIFAK UYELIGI

   Parti.ittifakKod tek: bugunku (2023) ittifaklar. Gecmis secimler de
   onunla hesaplaninca 2018 Millet Ittifaki'ndan Saadet duser, 2015'te
   (ittifak yokken) "Cumhur %61" gibi uydurma bir oran cikar.

   SecimIttifakKaynak : uyeligi secim bazinda tutulan secimler.
   SecimIttifak       : o secimlerde parti -> ittifak.

   Bir secim SecimIttifakKaynak'ta VARSA uyeligi SecimIttifak'tan okunur;
   satiri yoksa o secimde ittifak yok demektir (2015). YOKSA eskisi gibi
   Parti.ittifakKod kullanilir (elle tanimli / aktarilmamis secim).

   Ikisi de besleme --tanim-aktar --uygula ile dolar. Kaynagi kaynak
   DB'nin rel_secim_ittifak tablosu; orasi yalnizca OKUNUR.

   Secim tablosuna sutun eklenmedi: API bu tablolar yokken de calissin
   (betik henuz calistirilmamis makinede eskisi gibi davranir).

   Tekrar calistirilabilir; var olani bozmaz.
   ===================================================================== */

USE HT_SECIM;
GO

IF OBJECT_ID('dbo.SecimIttifakKaynak') IS NULL
CREATE TABLE dbo.SecimIttifakKaynak
(
    secimKod NVARCHAR(32) NOT NULL CONSTRAINT PK_SecimIttifakKaynak PRIMARY KEY,

    CONSTRAINT FK_SecimIttifakKaynak_Secim FOREIGN KEY (secimKod) REFERENCES dbo.Secim(kod) ON DELETE CASCADE
);
GO

IF OBJECT_ID('dbo.SecimIttifak') IS NULL
CREATE TABLE dbo.SecimIttifak
(
    secimKod   NVARCHAR(32) NOT NULL,
    partiKod   NVARCHAR(32) NOT NULL,
    ittifakKod NVARCHAR(32) NOT NULL,

    CONSTRAINT PK_SecimIttifak PRIMARY KEY (secimKod, partiKod),
    CONSTRAINT FK_SecimIttifak_Kaynak  FOREIGN KEY (secimKod)   REFERENCES dbo.SecimIttifakKaynak(secimKod) ON DELETE CASCADE,
    CONSTRAINT FK_SecimIttifak_Parti   FOREIGN KEY (partiKod)   REFERENCES dbo.Parti(kod),
    CONSTRAINT FK_SecimIttifak_Ittifak FOREIGN KEY (ittifakKod) REFERENCES dbo.Ittifak(kod)
);
GO

CREATE OR ALTER TRIGGER dbo.tr_SecimIttifakKaynak_surum ON dbo.SecimIttifakKaynak
    AFTER INSERT, UPDATE, DELETE AS EXEC dbo.sp_SurumArtir;
GO

CREATE OR ALTER TRIGGER dbo.tr_SecimIttifak_surum ON dbo.SecimIttifak
    AFTER INSERT, UPDATE, DELETE AS EXEC dbo.sp_SurumArtir;
GO

PRINT '06_secim_ittifak.sql tamam.';
GO
