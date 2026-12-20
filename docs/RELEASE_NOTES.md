## Yenilikler (0.3.6)

- **Güncelle her zaman en yeni sürümü kurar (Windows ve macOS):** **Güncelle** düğmesi, son kontrolden sonra daha yeni bir sürüm çıktıysa eskisini kuruyordu ve uyarı yeniden çıkıyordu. Artık düğmeye basınca en yeni sürüm bir kez daha sorulup o kuruluyor.
- 0.3.0 veya sonrasını kullanıyorsanız bu sürüm uygulamanın içinden önerilir.

## Yenilikler (0.3.5)

- **Oyun sırasında log kirliliği giderildi (Windows):** tam ekran bir oyun açıkken uygulama ile arka plan servisi arasındaki bağlantı tıkanabiliyor ve `service.log` dosyasına birkaç saniyede bir "All pipe instances are busy" satırı yazılıyordu. Servis artık durum bilgisini anında veriyor, uygulama aynı anda tek istek gönderiyor ve tray'deyken daha seyrek soruyor; aynı hata tekrar ederse log'a yalnızca bir kez yazılıyor. Discord bağlantısı bu sorundan etkilenmiyordu.
- 0.3.0 veya sonrasını kullanıyorsanız bu sürüm uygulamanın içinden önerilir.

## Yenilikler (0.3.4)

- **Güncelleme kontrolü 6 saatte bir:** uygulama yeni sürüm olup olmadığına artık günde bir kez yerine 6 saatte bir bakar (Windows ve macOS), böylece yeni sürümler daha çabuk görünür. **Ayarlar → Şimdi kontrol et** her zaman çalışır; kontrol **Ayarlar** bölümünden kapatılabilir.
- 0.3.0 veya sonrasını kullanıyorsanız bu sürüm uygulamanın içinden önerilir.

## Yenilikler (0.3.3)

- **Her Discord sunucusu için ayrı yöntem (Windows):** açılışta uygulama, Discord'un ihtiyaç duyduğu beş sunucunun (giriş, bağlantı, medya, güncelleme, indirme) her biri için çalışan en hafif yöntemi ayrı ayrı seçer. Bir ağ sunucuları farklı engelliyorsa yalnızca engeli aşılamayan sunucu daha güçlü bir yönteme geçer. Superonline'da Discord'un "Update failed" döngüsünde kalması bu yüzden oluyordu.
- **DiscordRoute'un kendi DPI bypass yöntemleri:** ilk TLS mesajını farklı noktalardan bölen, bir parçayı sıra dışı gönderen ya da sunucunun yok saydığı fazladan bir bayt ekleyen yöntemler eklendi. Ek sürücü ya da program gerektirmez. Hiçbir yöntemin geçemediği sunucular, eklenmişse WireGuard profili üzerinden gider.
- **Ses kontrolü:** açılışta Discord'un ses sunucularına UDP ile ulaşılıp ulaşılamadığına bakılır. Ulaşılamıyorsa ve bir WireGuard profili ekliyse ses onun üzerinden gider; yoksa durum satırı bunu söyler.
- **"Bağlantı sorunu" durumu:** Discord'a üst üste üç kontrolde ulaşılamazsa pencere "Açık" yerine "Bağlantı sorunu" gösterir ve bağlantı geri gelince kendiliğinden düzelir.
- **Düzeltmeler:** servis bazı durumlarda her denemede "engines.log is being used by another process" hatasıyla takılıyordu. Paket kaybı ölçümü bazı sağlayıcılarda gerçekte olmayan %40 kayıp gösteriyordu.
- **Ağ testi raporu:** her sunucu kendi adresinde test edilir, her hatanın sebebi yazılır; DiscordRoute'un kendi yöntemlerinden hangisinin çalıştığı ve ses bağlantısı da gösterilir.
- 0.3.0 veya sonrasını kullanıyorsanız bu sürüm uygulamanın içinden önerilir: beklemeden almak için **Ayarlar → Şimdi kontrol et**.

## Yenilikler (0.3.2)

- **Ağ testi raporu düzeltildi:** DNS düzeltmesi açıkken rapor, internet sağlayıcısının DNS'i Discord için yanlış cevap verse bile "DNS answers are correct" diyordu. Rapor artık ağın DNS sunucusunu doğrudan da soruyor, iki sonucu yan yana gösteriyor ve DNS düzeltmesinin açık olup olmadığını yazıyor. Yönlendirmede bir değişiklik yok.

## Yenilikler (0.3.1)

- **macOS'ta güncelleme bildirimi:** Mac uygulaması da günde bir kez yeni sürüm olup olmadığına bakar ve paneldeki güç düğmesinin üstünde bir uyarı gösterir. **Güncelle** düğmesi bu Mac'e uygun zip dosyasını indirir, `SHA256SUMS.txt` ile doğrular, uygulamayı yerinde değiştirip yeniden açar; ardından tek bir parola arka plan servisini günceller. Bunun için uygulamanın **Applications** klasöründe olması gerekir. **Ayarlar** bölümünden kapatılabilir.
- macOS'ta 0.3.0 veya daha eski bir sürüm kullanıyorsanız bu sürümü bir kez elle indirin; sonraki güncellemeler uygulamanın içinden gelir. Windows'ta 0.3.0 kullananlara bu sürüm uygulamanın içinden önerilir.

## Yenilikler (0.3.0)

- **Güncelleme bildirimi (Windows):** uygulama günde bir kez yeni sürüm olup olmadığına bakar. Yeni sürüm varsa pencerenin üstünde bir uyarı ve bir tray bildirimi gösterir. **Güncelle** düğmesi yeni sürümü indirir, `SHA256SUMS.txt` ile doğrular ve tek bir yönetici onayıyla kurar. **Ayarlar** bölümünden kapatılabilir.
- **Ağ değişince yeniden kontrol (Windows):** bilgisayar başka bir ağa geçtiğinde (başka bir Wi-Fi, telefon hotspot'u, başka bir internet sağlayıcısı) bağlantı yöntemi yeni ağa göre yeniden seçilir.

## Kurulum: Windows (Türkçe)

1. `DiscordRoute.exe` dosyasını indirip çalıştırın.
2. Windows "Windows protected your PC" uyarısı gösterirse **More info → Run anyway** seçin (uygulama henüz imzalı değil).
3. Ortadaki büyük düğmeye tıklayın. Tek seferlik kurulum için yönetici izni istenir (UAC), **Yes** deyin.
4. Düğme maviye dönünce Discord masaüstü uygulamasını açın (açıksa yeniden başlatın).

## Kurulum: macOS (Türkçe)

macOS 13 Ventura veya daha yenisi gerekir.

1. Apple Silicon (M1 ve sonrası) için `DiscordRoute-macOS-arm64.zip`, Intel Mac için `DiscordRoute-macOS-x64.zip` dosyasını indirip açın. `DiscordRoute.app` uygulamasını **Applications** klasörüne taşıyın.
2. Uygulamayı açın. Uygulama henüz Apple tarafından onaylı (notarized) olmadığı için macOS açmaz: **Done** deyin. Ardından **System Settings → Privacy & Security** bölümünü açıp aşağı kaydırın, "DiscordRoute was blocked" satırının yanındaki **Open Anyway** düğmesine tıklayın ve parolanızla onaylayın. Bu yalnızca bir kez gerekir.
3. Menü çubuğunda (ekranın sağ üstü) rota simgesine, ardından büyük düğmeye tıklayın. Tek seferlik kurulum yönetici parolanızı ister.
4. Düğme maviye dönünce Discord'u açın.

Uygulamanın Dock simgesi yoktur; menü çubuğundan çalışır. Kapatmak yönlendirmeyi durdurmaz. Kaldırmak için: **Ayarlar → Kaldır**.

## Sorun olursa

**Ayarlar → TANILAMA → Ağ testi → Başlat**, ardından **Raporu kopyala** ve raporu gönderin.
Yalnızca Discord yönlendirilir; diğer uygulamalar ve oyunlar normal bağlantınızı kullanır.

## What's new in 0.3.6

- **Update always installs the newest version (Windows and macOS):** when a newer version had come out since the last check, **Update** installed the older one and the notice came straight back. Clicking it now asks once more which version is the newest and installs that one.
- On 0.3.0 or later this version is offered inside the app.

## What's new in 0.3.5

- **No more log spam during games (Windows):** with a fullscreen game running, the connection between the app and the background service could clog, and `service.log` got an "All pipe instances are busy" line every few seconds. The service now answers status requests right away, the app sends one request at a time and asks less often from the tray, and a repeating error is logged once. Discord's connection was not affected.
- On 0.3.0 or later this version is offered inside the app.

## What's new in 0.3.4

- **Update check every 6 hours:** the app now looks for a new version every 6 hours instead of once a day (Windows and macOS), so new versions show up sooner. **Settings → Check now** works any time; the check can be turned off in **Settings**.
- On 0.3.0 or later this version is offered inside the app.

## What's new in 0.3.3

- **A method per Discord server (Windows):** at start the app picks, for each of the five servers Discord needs (login, gateway, media, updates, downloads), the lightest method that gets through. When a network treats servers differently, only the one that is still blocked moves to a stronger method. This is what kept Discord in its "Update failed" loop on Superonline.
- **DiscordRoute's own DPI bypass methods:** the first TLS message can now be cut at other points, have one piece sent out of order, or carry one extra byte the server drops. No extra driver or program. Servers no method reaches go through the WireGuard profile, if one is added.
- **Voice check:** at start the app checks whether Discord's voice servers answer over UDP. If not and a WireGuard profile is added, voice goes through it; otherwise the status says so.
- **"Connection problem" state:** when Discord cannot be reached for three checks in a row, the window shows "Connection problem" instead of "On", and goes back by itself once it can.
- **Fixes:** in some cases the service got stuck, failing every retry with "engines.log is being used by another process". The packet loss figure could show 40 % on some ISPs that Discord did not actually have.
- **Network check report:** each server is tested on its own address, every failure shows its cause, and the report shows which of DiscordRoute's own methods works and whether voice gets through.
- On 0.3.0 or later this version is offered inside the app: **Settings → Check now** to get it right away.

## What's new in 0.3.2

- **Network check report fixed:** with the DNS fix on, the report said "DNS answers are correct" even when the ISP's DNS gave wrong answers for Discord. It now also asks the network's DNS server directly, shows both results side by side and says whether the DNS fix is active. Routing itself is unchanged.

## What's new in 0.3.1

- **Update notifier on macOS:** the Mac app now also checks for a new version once a day and shows a notice above the power button in its panel. **Update** downloads the zip for this Mac, verifies it against `SHA256SUMS.txt`, replaces the app in place and reopens it; then one password updates the background service. This needs the app in **Applications**. It can be turned off in **Settings**.
- On macOS 0.3.0 or older: download this version once by hand; later updates come from inside the app. Windows 0.3.0 offers this version inside the app.

## What's new in 0.3.0

- **Update notifier (Windows):** once a day the app checks for a new version. When there is one, it shows a notice at the top of the window and a tray notification. **Update** downloads it, verifies it against `SHA256SUMS.txt` and installs it after one administrator prompt. It can be turned off in **Settings**.
- **Re-check on network change (Windows):** when the PC moves to another network (another Wi-Fi, a phone hotspot, another ISP), the connection method is chosen again for the new network.

## Install: Windows (English)

1. Download and run `DiscordRoute.exe`.
2. If Windows shows "Windows protected your PC", choose **More info → Run anyway** (the app is not signed yet).
3. Click the big button. The one-time setup asks for administrator rights (UAC): choose **Yes**.
4. When the button turns blue, open the Discord desktop app (restart it if it was open).

## Install: macOS (English)

Requires macOS 13 Ventura or later.

1. Download `DiscordRoute-macOS-arm64.zip` for Apple Silicon (M1 or later) or `DiscordRoute-macOS-x64.zip` for an Intel Mac and open it. Move `DiscordRoute.app` to the **Applications** folder.
2. Open the app. macOS does not open it because it is not notarized by Apple yet: click **Done**. Then open **System Settings → Privacy & Security**, scroll down, click **Open Anyway** next to "DiscordRoute was blocked" and confirm with your password. This is needed once.
3. Click the route icon in the menu bar (top right of the screen), then the big button. The one-time setup asks for your administrator password.
4. When the button turns blue, open Discord.

The app has no Dock icon; it lives in the menu bar. Quitting it does not stop routing. To remove it: **Settings → Uninstall**.

## If something does not work

**Settings → DIAGNOSTICS → Network check → Run**, then **Copy report** and send it.
Only Discord is routed; other apps and games keep your normal connection.

`SHA256SUMS.txt` lists the checksums of `DiscordRoute.exe` and both macOS zips.
