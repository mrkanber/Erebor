# Erebor

Windows için projeye göre düzenlenen parola kasası: her projenin VPN, RDP, SSH, veritabanı ve hesap kayıtları tek yerde.

[English](README.md) · Türkçe

Kasa standart bir KeePass dosyasıdır (KDBX 4, Argon2id) ve yalnız kendi bilgisayarında durur. Sunucu, hesap, ağ bağlantısı yok. Aynı dosya KeePassXC ve KeePassDX ile de açılır.

## Özellikler

- **Projeler** solda, kayıtlar ortada türüne göre gruplu: VPN, RDP, SSH, veritabanı, hesap, not.
- **Türe göre alanlar**: örneğin SSH için alias / host / port / kullanıcı / anahtar dosyası, veritabanı için tür / host / veritabanı / şema. İstenen ek alan eklenebilir, gizli işaretlenebilir.
- **Kayda tıklayınca parolası kopyalanır.** Kopyalanan değer Windows pano geçmişine düşmez, 1 dakika sonra silinir.
- **Tek tıkla:** Uzak Masaüstü'nü açma, Windows Terminal'de SSH oturumu, veritabanı bağlantı dizesini kopyalama, siteyi açma.
- **İki adımlı doğrulama kodları** (TOTP) canlı gösterilir.
- **Sürükle-bırak:** kayıtları projelere ya da çöp kutusuna taşı; çoklu seçim için Ctrl / Shift / Ctrl+A.
- **Bitwarden'dan içe aktarma** (şifresiz `.json`): klasörler proje olur, eski parolalar ve doğrulama kodları gelir, dışa aktarılan dosya sonra güvenli silinebilir.
- **Yedek:** "Yedek al" kasayı seçtiğin yere kopyalar ve kopyayı doğrular. Her kayıtta önceki sürüm dosyanın yanında `.yedek` olarak tutulur.
- **Kilitlenme:** Windows kilitlenince (Win+L), bilgisayar uykuya geçince ve uygulama kapanınca.
- **Kutucuk:** istediğin monitöre bırakabileceğin, her zaman üstte duran küçük logo. Yeri her monitör düzeni için ayrı hatırlanır, o monitör yoksa ekrana geri gelir. Görev çubuğunda tray simgesi de var.
- Koyu ve açık tema.

## Kurulum

1. Releases'tan `Erebor-<sürüm>-win-x64.zip`'i indir, istediğin yere çıkar (örneğin `C:\Programlar\Erebor`). `public` klasörü `Erebor.exe`'nin yanında kalmalı.
2. `Erebor.exe`'yi çalıştır. Uygulama imzasız olduğu için Windows SmartScreen uyarabilir: **Ek bilgi → Yine de çalıştır**.
3. Ana parolanı belirle. Kasa `Belgeler\Erebor\Erebor.kdbx` olarak oluşur. **Ana parolayı unutursan kurtarma yolu yok.**

Gereksinim: Windows 10 ya da 11 (64 bit) ve Microsoft Edge WebView2 Runtime (Windows 11'de zaten var). Sürüm .NET'i içinde getirir, başka bir şey kurmak gerekmez.

İsteğe bağlı:
- Masaüstü kısayolu: `Erebor.exe`'ye sağ tık → Gönder → Masaüstü.
- Windows'la başlasın: `shell:startup` klasörüne `Erebor.exe`'nin `--baslangic` argümanlı kısayolunu koy. Erebor açılışta yalnız kutucukla, kilitli başlar.

## Bitwarden'dan geçiş

1. Bitwarden'da **Araçlar → Kasayı dışa aktar → Dosya biçimi: .json** (şifreli olanı değil).
2. Erebor'da **İçe aktar → Dosyayı seç ve aktar**, dosyayı seç.
3. **Dosyayı güvenli sil**'e bas: dışa aktarılan dosyada bütün parolalar düz metin olarak duruyor.

Dosya ekleri Bitwarden'ın JSON dışa aktarımına girmiyor.

## Neler nerede

| Ne | Nerede |
|---|---|
| Kasa | `Belgeler\Erebor\Erebor.kdbx` (ya da açtığın herhangi bir `.kdbx`) |
| Önceki sürüm | aynı klasörde `.kdbx.yedek` |
| Ayarlar, kutucuk konumu | `%LOCALAPPDATA%\Erebor` |

Belirli bir dosyayı açmak: `Erebor.exe C:\yol\kasa.kdbx` (kayıtlı ayarı değiştirmez).

## Derleme

Windows'ta .NET 10 SDK ile:

```
cd src\Erebor
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o ..\..\release\Erebor
```

## Güvenlik notları

- Şifreleme, anahtar türetme ve dosya biçimi KeePassLib'den (KeePass 2.x'in kütüphanesi) gelir; bu uygulama için yazılmış kod değildir.
- Yeni kasalar Argon2id, 64 MiB bellek ve 16 turla oluşturulur.
- Uygulamanın içindeki sayfa süreç içinden sunulur; ağda dinleyen bir port yok.
- Erebor bağımsız bir denetimden geçmedi. Kasanın bir yedeğini bu bilgisayarın dışında tut.

## Lisans

GPL-2.0-or-later; çünkü Erebor, Dominik Reichl'in KeePass 2.x kütüphanesinin bir uyarlaması olan [KeePassLib.Standard](https://github.com/werdes/KeePassLib.Standard)'ı (GPL-2.0-or-later) kullanır. Bkz. [LICENSE](LICENSE).
