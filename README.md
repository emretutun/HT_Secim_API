# HT SEÇİM API

Seçim sonuçlarını servis eden REST API. Reji uygulamasının (HT_SECIM_REJI) ve C
ekranının (HT_SECIM_C_EKRAN) veri kaynağı; veriyi besleme servisinden
(HT_SECIM_BESLEME) alır. Elle düzeltme için bir yönetim paneli de barındırır.

ASP.NET Core 8, SQL Server Express.

```
Kaynak DB (webnews_secim)  --salt okunur-->  HT_SECIM_BESLEME
                                                   |  POST /api/v1/besleme (yazma anahtari)
                                                   v
                                             HT_SECIM_API  <-->  SQL Server (HT_SECIM)
                                                   |  GET /surum, /veri (okuma anahtari)
                                                   v
                                     HT_SECIM (reji)   HT_SECIM_C_EKRAN
```

API kaynak veritabanına hiç bağlanmaz; onu yalnızca besleme okur.

---

## Tasarımın özü: veritabanı yalnızca ham sayı tutar

Türetilmiş hiçbir değer veritabanında saklanmaz. Oran, geçerli oy, Türkiye satırı
ve milletvekili dağılımı **API'de hesaplanır**.

| Veritabanında | API'nin hesapladığı |
|---|---|
| `Oy.oy` — adet | `oran` = oy / geçerliOy × 10000 |
| `IlSonucu.toplamSandik`, `acilanSandik` — adet | `acilanSandik%` = açılan / toplam |
| `IlSonucu.secmenSayisi`, `gecersizOy` — adet | `katilim%` = (geçerli + geçersiz) / seçmen |
| — | `gecerliOy` = o ildeki oyların toplamı |
| — | **TÜRKİYE satırı** = 81 il + yurt dışı + gümrük; 2018 sonrası MV'de yalnızca 81 il (veritabanında yok, üretilir) |
| — | `vekil` = kaynağın yazdığı sayı; yoksa il bazında D'Hondt |

Bunun sonucu: **"veri kendi içinde tutarsız" diye bir durum oluşamaz.** İl
oranları her zaman tam 10000'e toplanır, ülke satırı her zaman illerin
toplamıdır, il vekilleri her zaman ilin kotasını tutar.

### Hesap ayrıntıları

**Yuvarlama.** `oran` tam sayı (yüzde ×100). Her kalem ayrı yuvarlanırsa toplam
9999 ya da 10001 çıkabiliyor. "En büyük kalan" yöntemi kullanılıyor: önce aşağı
yuvarlanır, artan birimler kesirli kısmı en büyük olanlara dağıtılır. Eşitlikte
koda göre sıralanır — aynı veri her zaman aynı sonucu verir.

**Baraj kuralı seçime göre değişir** ve `Secim` tablosunda tutulur, kodda sabit
değildir:

```
MV_2023, MV_2018  ->  ITTIFAK, 700    (ittifak toplami uzerinden)
MV_2015           ->  PARTI,  1000    (%10, parti basina - o yil ittifak yoktu)
CB_*, REF_*       ->  NULL            (vekil dagitimi yok)
```

> 2018'de yasal baraj %10'du; tabloda 700 yazıyor. Sonucu değiştirmiyor
> (bütün ittifaklar ikisinin de üstünde), ama düzeltilecekse yalnızca
> `Secim.barajOran` değişir.

**İttifaklar seçime göre tutulur.** Bir partinin ittifakı seçimden seçime
değişir: İYİ 2018'de Millet'teydi, 2015'te hiç ittifak yoktu. `SecimIttifak`
tablosu her seçimin kendi üyeliğini tutar (`sql/06_secim_ittifak.sql`), besleme
`--tanim-aktar` ile kaynaktan doldurur. `/api/v1/veri` her seçimde
`ittifakUyeleri` alanını gönderir:

```
"ittifakUyeleri": null                        -> partinin genel ittifaki kullanilir
"ittifakUyeleri": {}                          -> bu secimde ittifak yok (2015)
"ittifakUyeleri": {"AKP":"CUMHUR", ...}       -> bu secimin uyeligi
```

İttifak oranları ve vekil hesabı bu üyelikle yapılır. 06 hiç çalıştırılmamış
bir veritabanında API yine çalışır; o zaman bütün seçimler `null` döner.

**Vekil dağıtımı yasaya göre değişir.**

```
2023 (7393 sayili kanun)  ->  il bazinda D'Hondt, dogrudan partiler arasinda
2018 (7102 sayili kanun)  ->  once ittifaklar (ve ittifaksiz partiler) arasinda,
                              sonra her ittifakin payi kendi partileri arasinda
```

Kural `BarajTipi = ITTIFAK` ve yıl < 2022 olan seçimlere uygulanır.

**Toplu kalemler vekil almaz.** `Parti.toplu = 1` olan kalem (DİĞER) bir parti
değil, küçük partilerin ve bağımsızların toplamıdır; barajı geçse bile vekil
dağıtımına girmez. Girseydi gecenin ilk dakikalarında az sandıkla barajı aşıp
gerçek partilerin sandalyesini yiyebilirdi.

**Kendi hesabın sınırı:** yukarıdaki D'Hondt yalnızca kaynak o il için vekil
yazmadığında kullanılır (aşağıda "Milletvekili sayıları kaynaktan gelir"). Bu
hesapta her il tek seçim çevresi sayılır ve `Il.vekilKotasi` kullanılır; çok
çevreli illerde (İstanbul, Ankara, İzmir, Bursa) resmi sonuçtan birkaç sandalye
sapar. Örnek, 2018: AKP 297 / CHP 142 / HDP 69 / MHP 48 / İYİ 43 / SAADET 1
çıkar (resmi: 295 / 146 / 67 / 49 / 43 / 0). Kaynağın rakamıyla bu sapma yoktur.

**Yurtdışı (900) ve gümrük (901)** satırları TÜRKİYE toplamına **girer**; resmi
ülke geneli sonuç bu sandıkları da içerir. Tek istisna 2018 ve sonrasındaki
milletvekili seçimleri: o seçimlerde yurt dışı oyları seçim çevrelerine
dağıtıldığı için kaynağın il satırları bu oyları zaten içerir, 900 / 901 de
eklenirse iki kez sayılır. Kaynak verisiyle doğrulandı:

| Seçim | Türkiye toplamı | Sonuç | Resmi |
|---|---|---|---|
| CB 2023 | 81 il + yurt dışı + gümrük | Erdoğan 49,52 · Kılıçdaroğlu 44,88 | aynı |
| CB 2018 | 81 il + yurt dışı + gümrük | Erdoğan 52,59 · İnce 30,64 | aynı |
| REF 2017 | 81 il + yurt dışı + gümrük | Evet 51,41 | aynı |
| MV 2015 | 81 il + yurt dışı + gümrük | AKP 49,49 · CHP 25,31 | aynı (±0,01) |
| MV 2023 | yalnızca 81 il | AKP 35,63 · CHP 25,35 | aynı (±0,02) |
| MV 2018 | yalnızca 81 il | AKP 42,56 · CHP 22,64 | aynı (±0,01) |

Kural `Hesap.UlkeToplaminaGirer` içinde; milletvekili dağıtımı her durumda
yalnızca 81 ilde yapılır.

---

## Uçlar

Hepsi `X-API-KEY` başlığı ister. Swagger: `http://localhost:5188/swagger`

### Sistem

```
GET  /api/v1/saglik      servis durumu, verinin yasi, bayatlik uyarisi
GET  /api/v1/surum       surum numarasi ve son degisiklik zamani
GET  /api/v1/veri        butun veri tek pakette (~200 KB, ETag / 304)
```

### Tanımlar

```
GET  /api/v1/iller                 /api/v1/iller/{il}
GET  /api/v1/partiler              /api/v1/partiler/{kod}
GET  /api/v1/adaylar               /api/v1/adaylar/{kod}
GET  /api/v1/ittifaklar            /api/v1/ittifaklar/{kod}
GET  /api/v1/gruplar               /api/v1/gruplar/{kod}
GET  /api/v1/secimler              /api/v1/secimler/{secim}
```

### Sonuçlar

```
GET  /api/v1/secimler/{secim}/sonuclar
GET  /api/v1/secimler/{secim}/sonuclar/{il}
GET  /api/v1/secimler/{secim}/sonuclar/{il}/{kod}
GET  /api/v1/secimler/{secim}/siralama/{il}
GET  /api/v1/secimler/{secim}/kazanan/{il}
GET  /api/v1/secimler/{secim}/kazananlar
GET  /api/v1/secimler/{secim}/ittifaklar/{il}
GET  /api/v1/secimler/{secim}/vekiller
GET  /api/v1/secimler/{secim}/katilim            /api/v1/secimler/{secim}/katilim/{il}
GET  /api/v1/secimler/{secim}/kalemler/{kod}
GET  /api/v1/secimler/{secim}/kalemler/{kod}/enler?adet=10
GET  /api/v1/secimler/{secim}/karsilastir/{il}/{kod}?ile=MV_2018
```

`{il}` hem plaka hem ad kabul eder: `6`, `06`, `ankara`, `ANKARA`. Türkçe
büyük/küçük harf farkı için harfler sadeleştirilerek karşılaştırılır (İ/ı tuzağı).

**Örnek**

```
GET /api/v1/secimler/MV_2023/sonuclar/ankara/CHP

{"secim":"MV_2023","secimAdi":"MİLLETVEKİLİ SEÇİMİ","plaka":6,"il":"ANKARA",
 "kod":"CHP","ad":"CHP","oran":2874,"oranYazi":"28,74","oy":659296,
 "vekil":11,"sira":2}
```

### Yönetim (yazma yetkisi ister)

```
GET  /api/v1/yonetim/secenekler
GET  /api/v1/yonetim/sonuc/{secim}/{plaka}
PUT  /api/v1/yonetim/sonuc/{secim}/{plaka}
GET  /api/v1/yonetim/degisiklikler?adet=50
```

### Besleme (yazma yetkisi ister)

```
POST /api/v1/besleme             tam anlik goruntu: dogrula, tek transaction'da yaz
POST /api/v1/besleme/tanimlar    parti / ittifak tanimlari ("dene": true -> yazmaz)
POST /api/v1/besleme/nabiz       beslemenin tur sonu durumu (veri degistirmez)
POST /api/v1/besleme/sifirla     acilan sandik ve oylari sifirlar ("onay":"SIFIRLA")
GET  /api/v1/besleme/gecmis      son denemeler: kabul / red ve nedeni
```

Reddedilen besleme de **200** döner; cevaptaki `kabul` alanı sonucu söyler. Red
bir istemci hatası değil, normal bir iş sonucu.

**Geri gitme koruması** kaynağa göre değişir. XML gibi dosya kaynaklarında
açılan sandık ya da oy azalırsa dosyanın tamamı reddedilir (geç gelen eski
dosya, ajans sıfırlanması). SQL kaynağında azalma ajansın **düzeltmesi**
demektir: uyarıyla kabul edilir.

**Tek il paketi reddettiremez.** İki durumda il **bekletilir** — o il yazılmaz,
son sağlam haliyle kalır, diğer iller uygulanır:

- ilin açılan sandığı sıfıra indi;
- ilin kendi düşüşü (açılan sandık ya da oy) seçim toplamının `CokusYuzde`'sini
  tek başına aşıyor. Sıfırlanan il yeniden saymaya başlayıp az sandıkla geri
  geldiğinde olan budur.

İl eski seviyesine yaklaşınca kendiliğinden güncellenir; uzun sürerse BESLEME
UYARISI olarak görünür. Paketin tamamı yalnızca **yaygın** çöküşte reddedilir:
bekletilecek il sayısı sınırı aşıyorsa ya da küçük düşüşler toplamda eşiği
geçiyorsa. Eşikler `appsettings.json`'da.

**Kaynakta kaldırılan kalem sıfırlanır.** Gelmeyen parti satırına normalde
dokunulmaz (eksik gönderim ekranda partiyi sıfırlamasın). Ama ajans bir
düzeltmede satırı tamamen kaldırırsa eski oy bizde kalır ve geçerli oy kayıtlı
oyların toplamı olduğu için oranlar kayardı. Ayrım paketin kendisinden yapılır:
bir ilde gelen oyların toplamı o ilin geçerli oyuna **birebir eşitse** gönderim
eksiksizdir; pakette olmayan kalem sıfırlanır ve `SATIR KALDIRILDI
MV_2023/35/TKP: oy 7386 -> 0` uyarısı yazılır. Toplam tutmuyorsa hiçbir şeye
dokunulmaz. Yalnızca SQL kaynağında.

Kaldırılan satır pakete "0 oy" olarak eklenir, yani 0 gönderilmiş bir satırla
**aynı düşüş kontrollerinden** geçer: ajans büyük bir partinin satırını
yanlışlıkla silerse o il bekletilir, yaygınsa paket reddedilir.

**Nabız:** besleme her turun sonunda karantinadaki illeri ve güncellenemeyen
seçimleri bildirir. Bu bilgi `/api/v1/surum` cevabındaki `besleme` alanında
reji ve C ekranına gider; orada **BESLEME UYARISI** olarak görünür. API'nin
kendi beklettiği iller (sandığı sıfıra inen ya da büyük düşüş gösterenler) de
aynı listeye eklenir. Bu liste exe'nin yanındaki `bekletilen.json` dosyasına
yazılır: API yeniden başlasa da uyarı kaybolmaz. Seçim `sifirla` ile
sıfırlanınca ya da il yönetim panelinden elle düzeltilince listeden çıkar.
Uyarı, sorun `SorunGosterDakika` (varsayılan 2) dakikadan uzun sürerse çıkar.
Bellekte tutulur; API yeniden başlarsa bir sonraki turda (≈20 sn) yeniden
gelir, süre sayacı baştan başlar. API açıldıktan sonra `BeslemeSessizDakika`
boyunca **hiç nabız gelmezse** "BESLEME'den ... hiç nabız gelmedi" uyarısı
çıkar; besleme kullanılmayan kurulumda `NabizBekle: false` ile kapatılır.

**Kaynak yeni sonuç yazmazsa.** Kaynak erişilebilir ama veri değişmiyorsa
besleme "değişiklik yok" der ve nabız sürer; başka hiçbir uyarı çıkmaz. Bu
yüzden API, sayımı süren (sandıkların bir kısmı açılmış, %99'undan azı) bir
seçim `KaynakDurgunDakika` (15) boyunca değişmezse reji ve C ekranına
"MV_2027: son değişiklik 15 dk önce (sandıkların %43,2'si açık)" uyarısı
gönderir. Sayım başlamadan önce ve bittikten sonra uyarı verilmez.

**Baraj ham oyla ölçülür.** Ekranda gösterilen oran yuvarlanmıştır (%6,996 →
%7,00); baraj kontrolü yuvarlanmış oranla değil oy sayılarıyla yapılır,
ittifakta üyelerin oyları toplanır.

**Milletvekili sayıları kaynaktan gelir.** API vekilleri il bazında D'Hondt
ile hesaplayabiliyor, ama resmi dağıtım seçim bölgesi bazında yapılıyor
(İstanbul 3, Ankara 3, İzmir 2, Bursa 2) ve yurt dışı oyları da giriyor; il
toplamından hesaplanınca birkaç sandalye şaşıyor (2023: AKP 264, resmi 268).
Kaynak veritabanı doğru rakamı zaten yazıyor (`parti_oy.kazanilan_adet`; 2023
toplamı 600 ve resmi sonuçla aynı). Besleme bu sayıyı oy satırıyla birlikte
gönderir, API `KaynakVekil` tablosuna yazar (`sql/07_kaynak_vekil.sql`).

- Kaynak bir il için vekil yazdıysa o kullanılır; yazmadıysa o ilde API kendi
  hesabına döner. Kaynağın toplamı `Il.vekilKotasi` ile karşılaştırılmaz: kota
  seçimden seçime değişir (2015'te meclis 550; 2023'te Kocaeli 14, Tunceli 1),
  tabloda ise tek kota var. `Il.vekilKotasi` yalnızca API'nin kendi hesabında
  kullanılır ve **yeni seçimin kotalarıyla güncellenmelidir**.
- Seçimin `vekilKaynagi` alanı hangisinin kullanıldığını söyler: `KAYNAK`,
  `HESAP` ya da `KARISIK`.
- Yönetim panelinden bir ilin oyu elle düzeltilirse o ilin kaynak vekilleri
  silinir (artık o oylara ait değil), bir sonraki besleme paketi geri yazar.
- Tablo yoksa (betik çalıştırılmadıysa) API eskisi gibi kendisi hesaplar.
- `KARISIK` durumunda reji ve C ekranına uyarı gider: "MV_2027: 3 ilde
  milletvekili sayısı ajanstan değil, API hesabı (Ankara, …)". Operatör
  tahmini rakamı ajans rakamı sanmasın diye.

**Veritabanı koparsa.** API son okuduğu veriyi vermeye devam eder; sürüm
değişmediği için ekranlar "veri güncel" derdi. Bu yüzden uyarıların başına
"API veritabanına ulaşamıyor - ekrandaki veri 21:14 itibarıyla" yazılır,
bağlantı gelince kendiliğinden kalkar.

**Provada denenecekler:** beslemeyi durdurup API'yi yeniden başlatmak (iki
dakika sonra uyarı çıkmalı); kaynakta bir ilin sıfırlanması ve az sandıkla geri
gelmesi (il bekletilmeli, diğerleri güncellenmeli); kaynakta bir parti
satırının kalkması (`SATIR KALDIRILDI`); SQL Server'ı durdurup başlatmak
(ekranlar son sağlam veriyle devam etmeli). Bunların ilk üçü kopya
veritabanında denendi, gerçek besleme ile uçtan uca denenmedi.

---

## Neden hem toplu hem ayrıntılı uç var

Ayrıntılı uçlar API'nin yüzüdür: tek tek denenebilir, başka bir tüketici
geldiğinde işe yarar.

`/api/v1/veri` ise reji uygulaması içindir. Bir grafik sahnesinde 20-30 değer
vardır ve **hepsinin aynı ana ait olması gerekir**. Tek tek çekilirse aralarında
veri güncellenip ekranda yarısı eski bir tablo oluşabilir. Gerçek seçim
beslemeleri (AP, Bundeswahlleiter) de bu yüzden toplu anlık görüntü mantığıyla
çalışır.

İkisi de aynı bellekteki veriden servis edilir, ek SQL sorgusu yoktur.

---

## Önbellek ve dayanıklılık

Veri **sürüm numarasına bağlı** olarak önbellekte tutulur. `VeriSurum` tablosunu
bütün veri tablolarındaki trigger'lar günceller. Besleme yazarken satır başına
artış baskılanır (`sp_BeslemeBaslat` / `sp_BeslemeBitir`), iş bitince sürüm bir
kez artar; numara değişmediği sürece veritabanına hiç
gidilmez, hazır JSON döner.

**Veritabanına ulaşılamazsa hata dönmez.** Elimizdeki son sağlam veri servis
edilmeye devam eder, `X-Veri-Bayat: 1` başlığı ve sağlık ucuyla bildirilir. Canlı
yayında SQL'in bir anlık takılması ekranı boşaltmamalıdır.

**Sessiz besleme arızası** en tehlikeli hatadır: veri gelmeyi keser, API sağlıklı
görünür, ekranda 20 dakikadır aynı sayılar durur. `saglik` ucu bunun için
`veriYasiDakika` döner ve eşiği geçerse `"durum":"bayat"` der.

Bütün tablolar **tek sorguda ve tek SNAPSHOT'ta** okunur — arka arkaya okunsaydı
aralarında biri veriyi değiştirdiğinde yarısı eski bir tablo elde edilebilirdi.

---

## Güvenlik

İki ayrı anahtar (`appsettings.json` → `HtSecim`):

| Anahtar | Kim kullanır |
|---|---|
| `OkumaAnahtari` | Reji uygulaması, iş ortakları — yalnızca okur |
| `YazmaAnahtari` | Yönetim paneli ve besleme servisi. Okuma yetkisini de kapsar |

Ayrı olmalarının sebebi: okuma anahtarı birçok makineye dağıtılır ve er geç
sızar. Sızan bir anahtarla seçim verisinin değiştirilebilmesi kabul edilemez.

---

## Yönetim paneli

```
http://localhost:5188/yonetim/
```

İlk açılışta yazma anahtarını sorar, tarayıcıda saklar. Seçim ve il seçilir,
ham sayılar düzenlenir.

- Girilen her şey **adet**: sandık, seçmen, geçersiz oy, kalem kalem oy
- **Geçerli oy elle girilmez** — oyların toplamıdır, üstte canlı gösterilir
- Yüzdeler yazarken anında hesaplanır; reji kaydetmeden ekrana ne düşeceğini görür
- Tutarsız veri kaydedilemez (açılan > toplam sandık, kullanılan oy > seçmen)
- **TÜRKİYE satırı düzenlenemez** — illerden hesaplanır

### Denetim kaydı

Her değişiklik `Degisiklik` tablosuna yazılır: kim, ne zaman, hangi alan, eski →
yeni değer, açıklama. Canlı yayında ekrana yanlış bir sayı düştüğünde tek sorulan
şey "bunu kim ne zaman girdi" olur; kayıt tutulmazsa cevabı yoktur.

---

## Kurulum

### 1. Veritabanı

`sql/` klasöründeki script'ler **sırayla, yalnızca boş makinede, bir kez**:

| Dosya | İş |
|---|---|
| `01_sema.sql` | Veritabanı, 11 tablo, sürüm trigger'ları, snapshot izolasyonu |
| `02_aktar.ps1` | `veri.json` (aynı klasördeki) → veritabanı (başlangıç verisi) |
| `03_ham_sandik.sql` | `IlSonucu`'yu yüzdeden ham adede çevirir |
| `04_degisiklik.sql` | Denetim kaydı tablosu |
| `05_besleme.sql` | Besleme prosedürleri ve geçmişi — bu olmadan besleme çalışmaz |
| `06_secim_ittifak.sql` | Seçim bazında ittifak üyeliği (`SecimIttifakKaynak`, `SecimIttifak`) |
| `07_kaynak_vekil.sql` | Kaynağın yazdığı milletvekili sayıları (`KaynakVekil`) |

```
sqlcmd -S "localhost\SQLEXPRESS" -E -C -i sql\01_sema.sql
powershell -File sql\02_aktar.ps1
sqlcmd -S "localhost\SQLEXPRESS" -E -C -i sql\03_ham_sandik.sql
sqlcmd -S "localhost\SQLEXPRESS" -E -C -i sql\04_degisiklik.sql
sqlcmd -S "localhost\SQLEXPRESS" -E -C -i sql\05_besleme.sql
sqlcmd -S "localhost\SQLEXPRESS" -E -C -i sql\06_secim_ittifak.sql
sqlcmd -S "localhost\SQLEXPRESS" -E -C -i sql\07_kaynak_vekil.sql
```

> **Kurulu bir veritabanında 02 ve 03 çalıştırılmaz.** `02_aktar.ps1` başta
> bütün tabloları boşaltır, sonra `03`'ün kaldırdığı kolona yazmaya çalışıp yarıda
> kalır: veritabanı boş kalır. `03` de ikinci kez çalışmaz. `01`, `04`, `05`, `06`
> tekrar çalıştırılabilir ("yoksa oluştur"); `01` açık bağlantıları koparır, önce
> API kapatılır.

`02`'nin yüklediği başlangıç verisi **sentetiktir**. Yeni kurulan makinede
ardından:

1. API'yi başlat (aşağıda, 3. adım)
2. Besleme klasöründe: `HT_SECIM_BESLEME.exe --tanim-aktar` (deneme, yazmaz),
   sonra `--tanim-aktar --uygula` — parti, aday ve seçim bazında ittifaklar
3. Sentetik sayıları temizle; yoksa kaynaktan gelen doğru veri "çöküş" diye
   reddedilir:

```powershell
Invoke-RestMethod -Method Post -Uri "http://localhost:5188/api/v1/besleme/sifirla" `
  -Headers @{ "X-API-KEY" = "<yazma anahtari>" } -ContentType "application/json" `
  -Body '{"secimler":["MV_2023","CB_2023","MV_2018","CB_2018","MV_2015","REF_2017"],"onay":"SIFIRLA"}'
```

4. Beslemeyi başlat; güncel ve geçmiş seçimler kaynaktan dolar.

### Yedekten kurulum

Kurulu bir makinenin `.bak` yedeği başka makineye doğrudan geri yüklenebilir;
yukarıdaki adımlara gerek kalmaz. **Hedef makinede aynı ya da daha yeni SQL
Server sürümü olmalı:** veritabanı SQL Server 2025 Express (17.x) üzerinde;
bu yedek 2022 ve öncesine yüklenmez.

> **Dikkat:** PowerShell 5.1, BOM'suz dosyaları ANSI sanar ve içindeki Türkçe
> harfleri bozar. Bu klasördeki script'ler UTF-8 **BOM ile** kaydedilmelidir.

### 2. Ayarlar

`appsettings.json`:

```json
"ConnectionStrings": { "HtSecim": "Server=localhost\\SQLEXPRESS;Database=HT_SECIM;..." },
"HtSecim": {
  "Adres": "http://localhost:5188",
  "OkumaAnahtari": "...",
  "YazmaAnahtari": "...",
  "BayatDakika": 10
}
```

İsteğe bağlı geri gitme ayarları (yazılmazsa varsayılanlar):

| Ayar | Varsayılan | Ne için |
|---|---|---|
| `DuzeltmeKabulKaynaklari` | `SQL` | Azalmanın düzeltme sayıldığı kaynaklar |
| `CokusYuzde` | `1` | Toplam açılan sandık / oy bu yüzdeden fazla düşerse red. Tek bir il bunu kendi başına aşıyorsa o il bekletilir |
| `SifirlananIlBekletme` | `10` | Bir seçimde bekletilecek il (sıfıra inen ya da tek başına eşiği aşan) sayısı en fazla buysa iller bekletilir, paket reddedilmez (0: kapalı) |
| `CokusSifirlananIl` | `1` | Bekletme sınırı aşıldıktan sonra: sıfıra inen il sayısı buna ulaşırsa red |
| `KaynakDurgunDakika` | `15` | Sayımı süren seçim bu kadar dakika değişmezse uyar. `0` = kapalı |
| `NabizBekle` | `true` | API açıldıktan sonra hiç nabız gelmezse uyar. Besleme kullanılmıyorsa `false` |

### 3. Çalıştırma

```
dotnet run --project HT_Secim_API --urls http://localhost:5188
```

`UseHttpsRedirection` bilerek kapalıdır: reji uygulaması .NET Framework 4.7.2 ve
yerel ağda düz HTTP ile bağlanır. Gerçek dağıtımda API sertifikalı bir sunucunun
arkasına konur, kodda bir şey değişmez — reji uygulamasının `api` dosyasına
`https://...` yazılır.

---

## Klasörler

```
Controllers/   Veri, Tanimlar, Sonuclar, Yonetim, Besleme
Model/         JSON semasi ve cevap tipleri
Veri/          VeriDeposu (okuma + onbellek), YonetimDeposu (elle yazma),
               BeslemeDeposu (besleme yazma, geri gitme), TanimDeposu (tanim aktarimi),
               BeslemeNabzi (besleme uyarilari), Hesap (oran, D'Hondt), Arama
Guvenlik/      X-API-KEY filtresi ve yetki ayrimi
wwwroot/       Yonetim paneli
sql/           Sema ve aktarim script'leri
```

---

## Yapılmayanlar

Gerçek bir seçim gecesine çıkmadan önce eksikler:

- **Parti bazında anormal veri alarmı** — beslemede açılan sandık sıçraması
  uyarısı var; ama bir partinin tek güncellemede 20 puan sıçraması henüz
  yakalanmıyor
- **Ambargo bayrağı** — YSK resmi açıklama öncesi ambargo koyar
- **Windows Service** — API ve besleme elle başlatılıyor, makine yeniden
  başlarsa gelmiyor
- **Uçtan uca prova** — seçim gecesi ilk kez çalıştırılan hiçbir sistem sağ
  çıkmaz

---

## Not

Depodaki `sql/veri.json` yalnızca **ilk kurulumun başlangıç verisidir** ve
sentetiktir; il, parti, aday ve seçim tanımlarını getirir. Gerçek sonuçlar
kaynak veritabanından besleme ile gelir; kurulumdan sonra sentetik sayılar
`sifirla` ile temizlenir.
