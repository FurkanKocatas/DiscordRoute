using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DiscordRoute.App;

/// <summary>
/// UI strings in English and Turkish. XAML binds through the indexer
/// (<c>{Binding [Key], Source={x:Static local:Loc.Instance}}</c>), so switching the language in the
/// dropdown updates every bound text at once. Code uses <see cref="T"/>.
/// Turkish follows the project's writing rules: established technical terms stay in English
/// (DPI bypass, WireGuard, log, tray), no long dashes.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();
    public static string Lang { get; private set; } = "en";
    public static event Action? Changed;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string this[string key] => T(key);

    public static string T(string key) =>
        Lang == "tr" && Tr.TryGetValue(key, out var t) ? t : En.TryGetValue(key, out var e) ? e : key;

    public static string T(string key, params object[] args) => string.Format(T(key), args);

    public static void Set(string lang)
    {
        Lang = lang == "tr" ? "tr" : "en";
        Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs("Item[]"));
        Changed?.Invoke();
    }

    /// <summary>Turkish if the Windows display language is Turkish, else English.</summary>
    public static string DefaultLanguage() => (GetUserDefaultUILanguage() & 0x3FF) == 0x1F ? "tr" : "en";

    /// <summary>Status details come from the service in English; translate the known ones, pass others through.</summary>
    public static string Detail(string english)
    {
        if (Lang != "tr") return english;
        // The service appends these sentences to the base status, in this order.
        var suffixes = new (string En, string Tr)[]
        {
            (". Discord is not installed yet: its installer is routed too", ". Discord henüz kurulu değil: kurulum programı da yönlendiriliyor"),
            (". Discord DNS fixed", ". Discord DNS düzeltmesi açık"),
            (". Voice through WireGuard", ". Ses WireGuard üzerinden"),
            (". Voice may be blocked here; add a WireGuard profile", ". Ses bu ağda engelli olabilir; bir WireGuard profili ekleyin"),
        };
        var suffix = "";
        foreach (var (sufEn, sufTr) in suffixes)
        {
            if (!english.EndsWith(sufEn, StringComparison.Ordinal)) continue;
            english = english[..^sufEn.Length];
            suffix = sufTr + suffix;
        }
        if (english.StartsWith("Internal error: ", StringComparison.Ordinal))
            return "İç hata: " + english["Internal error: ".Length..] + suffix;
        if (english.StartsWith("Trying ", StringComparison.Ordinal))
            return "Deneniyor: " + english["Trying ".Length..] + suffix;
        return (Details.TryGetValue(english, out var tr) ? tr : english) + suffix;
    }

    [DllImport("kernel32.dll")]
    static extern ushort GetUserDefaultUILanguage();

    static readonly Dictionary<string, string> Details = new()
    {
        ["Off"] = "Kapalı",
        ["Checking your network"] = "Ağınız kontrol ediliyor",
        ["Starting engines"] = "Bileşenler başlatılıyor",
        ["DPI bypass (direct connection)"] = "DPI bypass (doğrudan bağlantı)",
        ["All Discord traffic goes through WireGuard"] = "Tüm Discord trafiği WireGuard üzerinden gidiyor",
        ["WireGuard profile missing: using DPI bypass"] = "WireGuard profili bulunamadı: DPI bypass kullanılıyor",
        ["Discord is not blocked here; DPI bypass kept on standby"] = "Discord bu ağda engelli değil; DPI bypass hazırda bekliyor",
        ["DPI bypass does not work here: using WireGuard"] = "DPI bypass bu ağda çalışmıyor: WireGuard kullanılıyor",
        ["DPI bypass may not work on this network; add a WireGuard profile"] = "DPI bypass bu ağda çalışmayabilir; bir WireGuard profili ekleyin",
        ["Waiting for Discord to be installed"] = "Discord'un kurulması bekleniyor",
        ["Network changed: checking again"] = "Ağ değişti: yeniden kontrol ediliyor",
        ["DPI bypass (direct connection, forged hello)"] = "DPI bypass (doğrudan bağlantı, sahte ClientHello)",
        ["Some Discord servers are still blocked on this network; add a WireGuard profile"] = "Bu ağda bazı Discord sunucuları hâlâ engelli; bir WireGuard profili ekleyin",
        ["Discord is not reachable through the bypass right now"] = "Discord'a şu an bypass üzerinden ulaşılamıyor",
        ["Finding a method for each Discord server"] = "Her Discord sunucusu için yöntem aranıyor",
        ["DPI bypass (direct connection, per-server methods)"] = "DPI bypass (doğrudan bağlantı, sunucuya göre yöntem)",
        ["DPI bypass, some Discord servers through WireGuard"] = "DPI bypass, bazı Discord sunucuları WireGuard üzerinden",
    };

    static readonly Dictionary<string, string> En = new()
    {
        ["State.Off"] = "Off",
        ["State.On"] = "On",
        ["State.Starting"] = "Starting",
        ["State.Waiting"] = "Waiting",
        ["State.Retrying"] = "Retrying",
        ["State.Degraded"] = "Connection problem",
        ["State.Unavailable"] = "Unavailable",
        ["State.Working"] = "Working",
        ["State.SettingUp"] = "Setting up",
        ["State.SetupFailed"] = "Setup failed",
        ["Detail.ClickToRoute"] = "Click to route Discord around the block",
        ["Detail.ClickToSetup"] = "Click to set up. A one-time install needs administrator rights.",
        ["Detail.Installing"] = "Installing the background service and engines...",
        ["Detail.SetupFailed"] = "Setup was cancelled or failed. Details: {0}",
        ["Detail.NotAnswering"] = "The background service is not answering. It restarts by itself; check the logs if this stays.",
        ["Detail.StartDiscord"] = "Start Discord to use it.",
        ["Detail.WaitingDiscord"] = "Install Discord; routing starts as soon as it is found.",
        ["Stats.Ping"] = "Ping",
        ["Stats.Loss"] = "Packet loss",
        ["Stats.Usage"] = "CPU / RAM",
        ["Stats.PingHint"] = "Round trip to Discord's nearest server. Discord's own voice ping is measured to the voice server, which is often farther away.",
        ["Stats.ApiCheck"] = "API check: {0} ms",
        ["Stats.Fail"] = "fail",
        ["Header.Settings"] = "Settings",
        ["Header.Back"] = "Back",
        ["Section.General"] = "GENERAL",
        ["Settings.Language"] = "Language",
        ["Section.Startup"] = "STARTUP",
        ["Settings.OpenAtSignIn"] = "Open when I sign in",
        ["Settings.OpenAtSignInHint"] = "Starts quietly in the tray.",
        ["Settings.TurnOnAtStartup"] = "Turn on when Windows starts",
        ["Settings.TurnOnAtStartupHint"] = "Restores your last on/off choice after a restart, even before you sign in.",
        ["Settings.CloseToTray"] = "Close to tray",
        ["Settings.CloseToTrayHint"] = "The window's close button keeps DiscordRoute in the tray.",
        ["Section.Connection"] = "CONNECTION",
        ["Settings.Method"] = "Method",
        ["Mode.Auto"] = "Automatic",
        ["Mode.Dpi"] = "DPI bypass",
        ["Mode.Wg"] = "WireGuard",
        ["Settings.ModeHint"] = "Automatic uses the DPI bypass when it works on your network and falls back to WireGuard if you added a profile.",
        ["Settings.NoWg"] = "No WireGuard profile",
        ["Settings.ChooseConf"] = "Choose .conf",
        ["Settings.ChooseWgTitle"] = "Choose a WireGuard profile",
        ["Settings.InvalidProfile"] = "Invalid profile: ",
        ["Settings.RouteVoice"] = "Route voice through the engine",
        ["Settings.RouteVoiceHint"] = "Off keeps voice and video on your normal connection (lowest latency). Turn on only if voice does not connect.",
        ["Settings.OpenLogs"] = "Open logs",
        ["Settings.Uninstall"] = "Uninstall",
        ["Settings.ServiceInfo"] = "Background service: {0}    Driver: {1}",
        ["Svc.Running"] = "running",
        ["Svc.Stopped"] = "stopped",
        ["Svc.NotInstalled"] = "not installed",
        ["Drv.Installed"] = "installed",
        ["Drv.Missing"] = "missing",
        ["Uninstall.Title"] = "Uninstall DiscordRoute",
        ["Uninstall.Body"] = "Remove DiscordRoute's service, engines and firewall rule?\nThe packet filter driver stays installed.",
        ["Tray.Open"] = "Open DiscordRoute",
        ["Tray.TurnOn"] = "Turn on",
        ["Tray.TurnOff"] = "Turn off",
        ["Tray.Exit"] = "Exit",
        ["Section.Diagnostics"] = "DIAGNOSTICS",
        ["Diag.RunTitle"] = "Network check",
        ["Diag.RunHint"] = "Tests how your ISP blocks Discord. Copy the report and send it if something does not work.",
        ["Diag.Run"] = "Run",
        ["Diag.Title"] = "DiscordRoute network check",
        ["Diag.Running"] = "Checking...",
        ["Diag.Copy"] = "Copy report",
        ["Diag.Copied"] = "Copied",
        ["Settings.AutoUpdate"] = "Check for updates",
        ["Settings.AutoUpdateHint"] = "Looks for a new version on GitHub every 6 hours. Nothing is installed until you click Update.",
        ["Settings.Version"] = "Version {0}",
        ["Settings.CheckNow"] = "Check now",
        ["Update.Available"] = "DiscordRoute {0} is available.",
        ["Update.AvailableShort"] = "{0} is available",
        ["Update.Install"] = "Update",
        ["Update.Retry"] = "Try again",
        ["Update.Downloading"] = "Downloading the update... {0} %",
        ["Update.Approve"] = "Approve the administrator prompt to finish the update.",
        ["Update.NotFinished"] = "The update to {0} did not finish. The current version keeps working.",
        ["Update.Failed"] = "Update failed: {0}",
        ["Update.Checking"] = "checking...",
        ["Update.UpToDate"] = "up to date",
        ["Update.CheckFailed"] = "Could not check for updates: {0}",
        ["Update.BalloonTitle"] = "DiscordRoute {0} is available",
        ["Update.BalloonBody"] = "Open DiscordRoute and click Update.",
        ["Tray.Update"] = "Update to {0}",
    };

    static readonly Dictionary<string, string> Tr = new()
    {
        ["State.Off"] = "Kapalı",
        ["State.On"] = "Açık",
        ["State.Starting"] = "Başlatılıyor",
        ["State.Waiting"] = "Bekleniyor",
        ["State.Retrying"] = "Yeniden deneniyor",
        ["State.Degraded"] = "Bağlantı sorunu",
        ["State.Unavailable"] = "Yanıt yok",
        ["State.Working"] = "İşleniyor",
        ["State.SettingUp"] = "Kuruluyor",
        ["State.SetupFailed"] = "Kurulum başarısız",
        ["Detail.ClickToRoute"] = "Discord engelini aşmak için tıklayın",
        ["Detail.ClickToSetup"] = "Kurulum için tıklayın. Tek seferlik kurulum yönetici izni ister.",
        ["Detail.Installing"] = "Arka plan servisi ve bileşenler kuruluyor...",
        ["Detail.SetupFailed"] = "Kurulum iptal edildi ya da başarısız oldu. Ayrıntılar: {0}",
        ["Detail.NotAnswering"] = "Arka plan servisi yanıt vermiyor. Kendiliğinden yeniden başlar; sorun sürerse log dosyalarına bakın.",
        ["Detail.StartDiscord"] = "Kullanmak için Discord'u başlatın.",
        ["Detail.WaitingDiscord"] = "Discord'u kurun; bulunduğu anda yönlendirme başlar.",
        ["Stats.Ping"] = "Ping",
        ["Stats.Loss"] = "Paket kaybı",
        ["Stats.Usage"] = "CPU / RAM",
        ["Stats.PingHint"] = "Discord'un en yakın sunucusuna gidiş dönüş süresi. Discord'un kendi ses ping'i ses sunucusuna ölçülür; o sunucu genelde daha uzaktadır.",
        ["Stats.ApiCheck"] = "API kontrolü: {0} ms",
        ["Stats.Fail"] = "hata",
        ["Header.Settings"] = "Ayarlar",
        ["Header.Back"] = "Geri",
        ["Section.General"] = "GENEL",
        ["Settings.Language"] = "Dil",
        ["Section.Startup"] = "BAŞLANGIÇ",
        ["Settings.OpenAtSignIn"] = "Oturum açınca başlat",
        ["Settings.OpenAtSignInHint"] = "Tray'de sessizce açılır.",
        ["Settings.TurnOnAtStartup"] = "Windows açılınca etkinleştir",
        ["Settings.TurnOnAtStartupHint"] = "Yeniden başlatmadan sonra, oturum açmadan önce bile son açık/kapalı seçiminizi uygular.",
        ["Settings.CloseToTray"] = "Kapatınca tray'de kalsın",
        ["Settings.CloseToTrayHint"] = "Pencereyi kapatmak DiscordRoute'u kapatmaz; tray'de çalışmaya devam eder.",
        ["Section.Connection"] = "BAĞLANTI",
        ["Settings.Method"] = "Yöntem",
        ["Mode.Auto"] = "Otomatik",
        ["Mode.Dpi"] = "DPI bypass",
        ["Mode.Wg"] = "WireGuard",
        ["Settings.ModeHint"] = "Otomatik: ağınızda çalışıyorsa DPI bypass kullanılır, çalışmıyorsa eklediğiniz WireGuard profiline geçilir.",
        ["Settings.NoWg"] = "WireGuard profili yok",
        ["Settings.ChooseConf"] = ".conf seç",
        ["Settings.ChooseWgTitle"] = "WireGuard profili seçin",
        ["Settings.InvalidProfile"] = "Geçersiz profil: ",
        ["Settings.RouteVoice"] = "Sesi de yönlendir",
        ["Settings.RouteVoiceHint"] = "Kapalıyken ses ve görüntü normal bağlantınızdan gider (en düşük gecikme). Yalnızca sese bağlanamıyorsanız açın.",
        ["Settings.OpenLogs"] = "Log klasörünü aç",
        ["Settings.Uninstall"] = "Kaldır",
        ["Settings.ServiceInfo"] = "Arka plan servisi: {0}    Sürücü: {1}",
        ["Svc.Running"] = "çalışıyor",
        ["Svc.Stopped"] = "durdu",
        ["Svc.NotInstalled"] = "kurulu değil",
        ["Drv.Installed"] = "kurulu",
        ["Drv.Missing"] = "eksik",
        ["Uninstall.Title"] = "DiscordRoute'u kaldır",
        ["Uninstall.Body"] = "DiscordRoute'un servisi, bileşenleri ve güvenlik duvarı kuralı kaldırılsın mı?\nPaket filtresi sürücüsü kurulu kalır.",
        ["Tray.Open"] = "DiscordRoute'u aç",
        ["Tray.TurnOn"] = "Etkinleştir",
        ["Tray.TurnOff"] = "Devre dışı bırak",
        ["Tray.Exit"] = "Çıkış",
        ["Section.Diagnostics"] = "TANILAMA",
        ["Diag.RunTitle"] = "Ağ testi",
        ["Diag.RunHint"] = "İnternet sağlayıcınızın Discord'u nasıl engellediğini test eder. Bir sorun olursa raporu kopyalayıp gönderin.",
        ["Diag.Run"] = "Başlat",
        ["Diag.Title"] = "DiscordRoute ağ testi",
        ["Diag.Running"] = "Kontrol ediliyor...",
        ["Diag.Copy"] = "Raporu kopyala",
        ["Diag.Copied"] = "Kopyalandı",
        ["Settings.AutoUpdate"] = "Güncellemeleri kontrol et",
        ["Settings.AutoUpdateHint"] = "6 saatte bir GitHub'da yeni sürüm olup olmadığına bakar. Güncelle'ye tıklamadan hiçbir şey kurulmaz.",
        ["Settings.Version"] = "Sürüm {0}",
        ["Settings.CheckNow"] = "Şimdi kontrol et",
        ["Update.Available"] = "DiscordRoute {0} çıktı.",
        ["Update.AvailableShort"] = "{0} çıktı",
        ["Update.Install"] = "Güncelle",
        ["Update.Retry"] = "Tekrar dene",
        ["Update.Downloading"] = "Güncelleme indiriliyor... %{0}",
        ["Update.Approve"] = "Güncellemeyi tamamlamak için yönetici izni penceresini onaylayın.",
        ["Update.NotFinished"] = "{0} güncellemesi tamamlanmadı. Mevcut sürüm çalışmaya devam ediyor.",
        ["Update.Failed"] = "Güncelleme başarısız: {0}",
        ["Update.Checking"] = "kontrol ediliyor...",
        ["Update.UpToDate"] = "güncel",
        ["Update.CheckFailed"] = "Güncelleme kontrolü yapılamadı: {0}",
        ["Update.BalloonTitle"] = "DiscordRoute {0} çıktı",
        ["Update.BalloonBody"] = "DiscordRoute'u açıp Güncelle'ye tıklayın.",
        ["Tray.Update"] = "{0} sürümüne güncelle",
    };
}
