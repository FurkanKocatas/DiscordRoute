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
