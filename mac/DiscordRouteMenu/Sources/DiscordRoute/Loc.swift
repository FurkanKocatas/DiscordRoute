import Foundation

/// UI strings in English and Turkish, worded like the Windows app (src/DiscordRoute.App/Loc.cs) with
/// the Windows-only parts adapted (menu bar instead of tray, Mac instead of Windows, no driver).
/// Turkish keeps established technical terms in English (DPI bypass, WireGuard, log); no long dashes.
enum Loc {
    static var lang = "en"

    static func t(_ key: String) -> String {
        if lang == "tr", let s = tr[key] { return s }
        return en[key] ?? key
    }

    static func t(_ key: String, _ args: CVarArg...) -> String { String(format: t(key), arguments: args) }

    /// Turkish if the Mac's preferred language is Turkish, else English.
    static func defaultLanguage() -> String {
        Locale.preferredLanguages.first?.lowercased().hasPrefix("tr") == true ? "tr" : "en"
    }

    /// Status details come from the daemon in English; translate the known ones, pass others through.
    static func detail(_ english: String) -> String {
        guard lang == "tr" else { return english }
        var text = english, suffix = ""
        for (sufEn, sufTr) in [(". Discord DNS fixed", ". Discord DNS düzeltmesi açık")] where text.hasSuffix(sufEn) {
            text = String(text.dropLast(sufEn.count))
            suffix = sufTr + suffix
        }
        if text.hasPrefix("Internal error: ") { return "İç hata: " + text.dropFirst("Internal error: ".count) + suffix }
        if text.hasPrefix("Trying ") { return "Deneniyor: " + text.dropFirst("Trying ".count) + suffix }
        return (details[text] ?? text) + suffix
    }

    static let details: [String: String] = [
        "Off": "Kapalı",
        "Checking your network": "Ağınız kontrol ediliyor",
        "Starting engines": "Bileşenler başlatılıyor",
        "DPI bypass (direct connection)": "DPI bypass (doğrudan bağlantı)",
        "All Discord traffic goes through WireGuard": "Tüm Discord trafiği WireGuard üzerinden gidiyor",
        "WireGuard profile missing: using DPI bypass": "WireGuard profili bulunamadı: DPI bypass kullanılıyor",
        "Discord is not blocked here; DPI bypass kept on standby": "Discord bu ağda engelli değil; DPI bypass hazırda bekliyor",
        "DPI bypass does not work here: using WireGuard": "DPI bypass bu ağda çalışmıyor: WireGuard kullanılıyor",
        "DPI bypass may not work on this network; add a WireGuard profile": "DPI bypass bu ağda çalışmayabilir; bir WireGuard profili ekleyin",
    ]

    static let en: [String: String] = [
        "State.Off": "Off",
        "State.On": "On",
        "State.Starting": "Starting",
        "State.Waiting": "Waiting",
        "State.Retrying": "Retrying",
        "State.Unavailable": "Unavailable",
        "State.Working": "Working",
        "State.SettingUp": "Setting up",
        "State.SetupFailed": "Setup failed",
        "State.Update": "Update needed",
        "Detail.ClickToRoute": "Click to route Discord around the block",
        "Detail.ClickToSetup": "Click to set up. A one-time install needs your administrator password.",
        "Detail.ClickToUpdate": "Click to update the background service to this version (administrator password).",
        "Detail.Installing": "Installing the background service and engines...",
        "Detail.SetupFailed": "Setup was cancelled or failed. Details: %@",
        "Detail.NotAnswering": "The background service is not answering. It restarts by itself; check the logs if this stays.",
        "Detail.StartDiscord": "Start Discord to use it.",
        "Stats.Ping": "Ping",
        "Stats.Loss": "Packet loss",
        "Stats.Usage": "CPU / RAM",
        "Stats.PingHint": "Round trip to Discord's nearest server. Discord's own voice ping is measured to the voice server, which is often farther away.",
        "Stats.ApiCheck": "API check: %@ ms",
        "Stats.Fail": "fail",
        "Header.Settings": "Settings",
        "Header.Back": "Back",
        "Section.General": "GENERAL",
        "Settings.Language": "Language",
        "Section.Startup": "STARTUP",
        "Settings.OpenAtSignIn": "Open at login",
        "Settings.OpenAtSignInHint": "Starts quietly in the menu bar.",
        "Settings.TurnOnAtStartup": "Turn on when the Mac starts",
        "Settings.TurnOnAtStartupHint": "Restores your last on/off choice after a restart, even before you log in.",
        "Section.Connection": "CONNECTION",
        "Settings.Method": "Method",
        "Mode.Auto": "Automatic",
        "Mode.Dpi": "DPI bypass",
        "Mode.Wg": "WireGuard",
        "Settings.ModeHint": "Automatic uses the DPI bypass when it works on your network and falls back to WireGuard if you added a profile.",
        "Settings.NoWg": "No WireGuard profile",
        "Settings.WgLoaded": "WireGuard profile imported",
        "Settings.ChooseConf": "Choose .conf",
        "Settings.ChooseWgTitle": "Choose a WireGuard profile",
        "Settings.InvalidProfile": "Invalid profile: ",
        "Settings.RouteVoice": "Route voice through the engine",
        "Settings.RouteVoiceHint": "Off keeps voice and video on your normal connection (lowest latency). Turn on only if voice does not connect.",
        "Settings.OpenLogs": "Open logs",
        "Settings.Uninstall": "Uninstall",
        "Settings.ServiceInfo": "Background service: %@",
        "Svc.Running": "running",
        "Svc.Stopped": "not answering",
        "Svc.NotInstalled": "not installed",
        "Uninstall.Title": "Uninstall DiscordRoute",
        "Uninstall.Body": "Remove DiscordRoute's background service, engines and settings? Your Mac's network settings are left as they were.",
        "Uninstall.Done": "DiscordRoute was removed. You can now move DiscordRoute.app to the Trash.",
        "Uninstall.Failed": "Uninstall was cancelled or failed: %@",
        "Common.Cancel": "Cancel",
        "Admin.Install": "DiscordRoute wants to install its background service.",
        "Admin.Uninstall": "DiscordRoute wants to remove its background service.",
        "Menu.Quit": "Quit",
        "Menu.QuitHint": "Routing keeps running in the background.",
        "Section.Diagnostics": "DIAGNOSTICS",
        "Diag.RunTitle": "Network check",
        "Diag.RunHint": "Tests how your ISP blocks Discord. Copy the report and send it if something does not work.",
        "Diag.Run": "Run",
        "Diag.Title": "DiscordRoute network check",
        "Diag.Running": "Checking...",
        "Diag.Copy": "Copy report",
        "Diag.Copied": "Copied",
        "Diag.Failed": "The background service did not return a report.",
    ]

    static let tr: [String: String] = [
        "State.Off": "Kapalı",
        "State.On": "Açık",
        "State.Starting": "Başlatılıyor",
        "State.Waiting": "Bekleniyor",
        "State.Retrying": "Yeniden deneniyor",
        "State.Unavailable": "Yanıt yok",
        "State.Working": "İşleniyor",
        "State.SettingUp": "Kuruluyor",
        "State.SetupFailed": "Kurulum başarısız",
        "State.Update": "Güncelleme gerekli",
        "Detail.ClickToRoute": "Discord engelini aşmak için tıklayın",
        "Detail.ClickToSetup": "Kurulum için tıklayın. Tek seferlik kurulum yönetici parolanızı ister.",
        "Detail.ClickToUpdate": "Arka plan servisini bu sürüme güncellemek için tıklayın (yönetici parolası).",
        "Detail.Installing": "Arka plan servisi ve bileşenler kuruluyor...",
        "Detail.SetupFailed": "Kurulum iptal edildi ya da başarısız oldu. Ayrıntılar: %@",
        "Detail.NotAnswering": "Arka plan servisi yanıt vermiyor. Kendiliğinden yeniden başlar; sorun sürerse log dosyalarına bakın.",
        "Detail.StartDiscord": "Kullanmak için Discord'u başlatın.",
        "Stats.Ping": "Ping",
        "Stats.Loss": "Paket kaybı",
        "Stats.Usage": "CPU / RAM",
        "Stats.PingHint": "Discord'un en yakın sunucusuna gidiş dönüş süresi. Discord'un kendi ses ping'i ses sunucusuna ölçülür; o sunucu genelde daha uzaktadır.",
        "Stats.ApiCheck": "API kontrolü: %@ ms",
        "Stats.Fail": "hata",
        "Header.Settings": "Ayarlar",
        "Header.Back": "Geri",
        "Section.General": "GENEL",
        "Settings.Language": "Dil",
        "Section.Startup": "BAŞLANGIÇ",
        "Settings.OpenAtSignIn": "Oturum açınca başlat",
        "Settings.OpenAtSignInHint": "Menü çubuğunda sessizce açılır.",
        "Settings.TurnOnAtStartup": "Mac açılınca etkinleştir",
        "Settings.TurnOnAtStartupHint": "Yeniden başlatmadan sonra, oturum açmadan önce bile son açık/kapalı seçiminizi uygular.",
        "Section.Connection": "BAĞLANTI",
        "Settings.Method": "Yöntem",
        "Mode.Auto": "Otomatik",
        "Mode.Dpi": "DPI bypass",
        "Mode.Wg": "WireGuard",
        "Settings.ModeHint": "Otomatik: ağınızda çalışıyorsa DPI bypass kullanılır, çalışmıyorsa eklediğiniz WireGuard profiline geçilir.",
        "Settings.NoWg": "WireGuard profili yok",
        "Settings.WgLoaded": "WireGuard profili yüklendi",
        "Settings.ChooseConf": ".conf seç",
        "Settings.ChooseWgTitle": "WireGuard profili seçin",
        "Settings.InvalidProfile": "Geçersiz profil: ",
        "Settings.RouteVoice": "Sesi de yönlendir",
        "Settings.RouteVoiceHint": "Kapalıyken ses ve görüntü normal bağlantınızdan gider (en düşük gecikme). Yalnızca sese bağlanamıyorsanız açın.",
        "Settings.OpenLogs": "Log klasörünü aç",
        "Settings.Uninstall": "Kaldır",
        "Settings.ServiceInfo": "Arka plan servisi: %@",
        "Svc.Running": "çalışıyor",
        "Svc.Stopped": "yanıt vermiyor",
        "Svc.NotInstalled": "kurulu değil",
        "Uninstall.Title": "DiscordRoute'u kaldır",
        "Uninstall.Body": "DiscordRoute'un arka plan servisi, bileşenleri ve ayarları kaldırılsın mı? Mac'inizin ağ ayarları olduğu gibi kalır.",
        "Uninstall.Done": "DiscordRoute kaldırıldı. Artık DiscordRoute.app'i Çöp Sepeti'ne taşıyabilirsiniz.",
        "Uninstall.Failed": "Kaldırma iptal edildi ya da başarısız oldu: %@",
        "Common.Cancel": "İptal",
        "Admin.Install": "DiscordRoute arka plan servisini kurmak istiyor.",
        "Admin.Uninstall": "DiscordRoute arka plan servisini kaldırmak istiyor.",
        "Menu.Quit": "Çıkış",
        "Menu.QuitHint": "Yönlendirme arka planda çalışmaya devam eder.",
        "Section.Diagnostics": "TANILAMA",
        "Diag.RunTitle": "Ağ testi",
        "Diag.RunHint": "İnternet sağlayıcınızın Discord'u nasıl engellediğini test eder. Bir sorun olursa raporu kopyalayıp gönderin.",
        "Diag.Run": "Başlat",
        "Diag.Title": "DiscordRoute ağ testi",
        "Diag.Running": "Kontrol ediliyor...",
        "Diag.Copy": "Raporu kopyala",
        "Diag.Copied": "Kopyalandı",
        "Diag.Failed": "Arka plan servisi rapor döndürmedi.",
    ]
}
