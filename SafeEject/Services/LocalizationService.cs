using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace SafeEject.Services;

public record LanguageOption(string Code, string DisplayName);

/// <summary>
/// Live 4-language localization service (English, Thai, Japanese, Simplified Chinese).
/// Auto-detects Windows UI language on first launch and persists manual changes.
/// </summary>
public class LocalizationService : INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    public static readonly List<LanguageOption> SupportedLanguages = new()
    {
        new("en", "EN — English"),
        new("th", "ไทย — Thai"),
        new("ja", "日本語 — Japanese"),
        new("zh", "简体中文 — Chinese")
    };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SafeEject",
        "settings.json");

    private string _currentLanguage = "en";

    public string CurrentLanguage
    {
        get => _currentLanguage;
        set
        {
            string normalized = NormalizeLanguage(value);
            if (_currentLanguage != normalized)
            {
                _currentLanguage = normalized;
                SaveLanguagePreference(normalized);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private LocalizationService()
    {
        _currentLanguage = LoadSavedLanguage() ?? DetectSystemLanguage();
    }

    public string Get(string key)
    {
        if (Strings.TryGetValue(_currentLanguage, out var dict) && dict.TryGetValue(key, out var val))
            return val;
        if (Strings["en"].TryGetValue(key, out var fallback))
            return fallback;
        return key;
    }

    public string Format(string key, params object[] args) => string.Format(Get(key), args);

    // Strongly-typed properties for clean XAML {Binding ...}
    public string AppTitle => Get("AppTitle");
    public string AppSubtitle => Get("AppSubtitle");
    public string BtnRefresh => Get("BtnRefresh");
    public string BtnHideToTray => Get("BtnHideToTray");
    public string BtnEject => Get("BtnEject");
    public string BtnScan => Get("BtnScan");
    public string BtnCloseAndEject => Get("BtnCloseAndEject");
    public string BtnDeepUnlock => Get("BtnDeepUnlock");
    public string BtnRescan => Get("BtnRescan");
    public string BtnDismiss => Get("BtnDismiss");
    public string ChkRunAtStartup => Get("ChkRunAtStartup");
    public string EmptyTitle => Get("EmptyTitle");
    public string EmptySubtitle => Get("EmptySubtitle");
    public string FooterReady => Get("FooterReady");
    public string ModeStandard => Get("ModeStandard");
    public string ModeAdmin => Get("ModeAdmin");
    public string TrayHeader => Get("TrayHeader");
    public string TrayNoDrives => Get("TrayNoDrives");
    public string TrayOpen => Get("TrayOpen");
    public string TrayRefresh => Get("TrayRefresh");
    public string TrayStartup => Get("TrayStartup");
    public string TrayExit => Get("TrayExit");
    public string InlineBlockerHeader => Get("InlineBlockerHeader");
    public string DeepUnlockTooltip => Get("DeepUnlockTooltip");

    private static string DetectSystemLanguage()
    {
        string twoLetter = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        return twoLetter switch
        {
            "th" => "th",
            "ja" => "ja",
            "zh" => "zh",
            _ => "en"
        };
    }

    private static string NormalizeLanguage(string? code) => (code?.ToLowerInvariant()) switch
    {
        "th" => "th",
        "ja" => "ja",
        "zh" or "zh-cn" or "zh-hans" => "zh",
        _ => "en"
    };

    private static string? LoadSavedLanguage()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            if (doc.RootElement.TryGetProperty("language", out var prop))
                return NormalizeLanguage(prop.GetString());
        }
        catch { }
        return null;
    }

    private static void SaveLanguagePreference(string lang)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new { language = lang }));
        }
        catch { }
    }

    private static readonly Dictionary<string, Dictionary<string, string>> Strings = new()
    {
        ["en"] = new()
        {
            ["AppTitle"] = "SafeEject",
            ["AppSubtitle"] = "One-click safe eject for external drives • Multi-partition • Lock detection",
            ["BtnRefresh"] = "Refresh",
            ["BtnHideToTray"] = "Tray",
            ["BtnEject"] = "Eject",
            ["BtnScan"] = "Check Locks",
            ["BtnCloseAndEject"] = "Close Selected & Eject",
            ["BtnDeepUnlock"] = "Deep Unlock & Eject (Admin)",
            ["BtnRescan"] = "Re-scan",
            ["BtnDismiss"] = "Close Panel",
            ["ChkRunAtStartup"] = "Start with Windows",
            ["EmptyTitle"] = "No external drives connected",
            ["EmptySubtitle"] = "Plug in a USB drive or external HDD — it will appear here automatically. Your system drive (C:) is always protected.",
            ["FooterReady"] = "Ready — closing this window keeps SafeEject in the System Tray",
            ["ModeStandard"] = "Standard Mode",
            ["ModeAdmin"] = "Administrator ✓",
            ["TrayHeader"] = "Connected External Drives",
            ["TrayNoDrives"] = "  (No external drives found)",
            ["TrayOpen"] = "Open SafeEject",
            ["TrayRefresh"] = "Refresh Drives",
            ["TrayStartup"] = "Start with Windows",
            ["TrayExit"] = "Exit",
            ["InlineBlockerHeader"] = "Processes using this drive",
            ["DeepUnlockTooltip"] = "Requests Admin (UAC) to flush write cache, dismount volume, offline disk temporarily, and safely eject hardware.",
            ["StatusScanning"] = "Scanning locks on {0}...",
            ["StatusEjecting"] = "Safely ejecting {0}...",
            ["StatusDeepUnlocking"] = "Running Admin Deep Unlock & Eject on {0}...",
            ["StatusClosing"] = "Closing selected processes...",
            ["StatusFoundDisks"] = "{0} external drive(s) detected • Updated {1}",
            ["StatusNoDisks"] = "No external drives connected",
            ["StatusNoLocks"] = "No locking processes found on {0} — ready to eject safely",
            ["StatusEjectSuccess"] = "\"{0}\" ({1}) safely ejected — you can unplug the USB cable now.",
            ["StatusBlockedCount"] = "{0} process(es) are using {1}. Choose what to close or use Deep Unlock (Admin).",
            ["StatusSystemOnlyBlock"] = "No user apps are open, but System / Antivirus ({0}) is holding {1}. Click \"Deep Unlock & Eject (Admin)\" to flush cache & safely eject.",
            ["StatusVetoGeneric"] = "Windows refused ejection ({0}). Try \"Deep Unlock & Eject (Admin)\" to flush & release system locks.",
            ["ConfirmDeepUnlockTitle"] = "Confirm Deep Unlock & Eject (Admin)",
            ["ConfirmDeepUnlockBody"] = "This will request Administrator permission (UAC) to:\n1. Flush all write cache to \"{0}\"\n2. Dismount & temporarily offline {1}\n3. Safely eject hardware so the HDD parks its heads\n\nSafe as long as no file copy is currently in progress. Continue?",
            ["CatUserApp"] = "App",
            ["CatExplorerHelper"] = "Explorer Helper (Safe)",
            ["CatExplorer"] = "Explorer Window",
            ["CatService"] = "Windows Service",
            ["CatSecurity"] = "Antivirus (Protected)",
            ["CatSystem"] = "System (Protected)",
            ["HintUserApp"] = "Will close gracefully first before terminating.",
            ["HintExplorerHelper"] = "Background Explorer helper (/factory) — safe to close without affecting Taskbar.",
            ["HintExplorer"] = "Closes only the Explorer window browsing this drive (Taskbar stays intact).",
            ["HintService"] = "Background Windows service (e.g. Thumbnail / Indexer).",
            ["HintSecurity"] = "Protected antivirus service cannot be killed — use Deep Unlock & Eject (Admin) instead.",
            ["HintSystem"] = "Windows Kernel (PID 4) — cannot be killed; use Deep Unlock & Eject (Admin) instead.",
            ["SpaceFormat"] = "{0} free of {1} ({2})",
            ["PartitionsSingle"] = "1 Partition",
            ["PartitionsMulti"] = "{0} Partitions",
            ["AlreadyRunning"] = "SafeEject is already running in the System Tray.",
            ["TraySuccessTitle"] = "Safe to Remove Hardware",
            ["MsixStartupOpened"] = "Opened Windows Startup Apps — toggle SafeEject on or off there."
        },
        ["th"] = new()
        {
            ["AppTitle"] = "SafeEject",
            ["AppSubtitle"] = "ถอด External HDD อย่างปลอดภัยในคลิกเดียว • รองรับหลาย Partition • ตรวจจับตัวล็อก",
            ["BtnRefresh"] = "รีเฟรช",
            ["BtnHideToTray"] = "ซ่อนลง Tray",
            ["BtnEject"] = "Eject",
            ["BtnScan"] = "ตรวจตัวล็อก",
            ["BtnCloseAndEject"] = "ปิดรายการที่เลือก แล้ว Eject",
            ["BtnDeepUnlock"] = "ปลดล็อกเชิงลึก & Eject (Admin)",
            ["BtnRescan"] = "สแกนใหม่",
            ["BtnDismiss"] = "พับเก็บ",
            ["ChkRunAtStartup"] = "เปิดพร้อม Windows",
            ["EmptyTitle"] = "ไม่พบ External HDD หรือ USB ที่เชื่อมต่ออยู่",
            ["EmptySubtitle"] = "เสียบ External HDD แล้วรายการจะขึ้นอัตโนมัติ (ไดรฟ์ระบบ C: ถูกซ่อนไว้เพื่อความปลอดภัยเสมอ)",
            ["FooterReady"] = "พร้อมใช้งาน — ปิดหน้าต่างนี้จะซ่อนโปรแกรมไว้ที่ System Tray",
            ["ModeStandard"] = "โหมดปกติ",
            ["ModeAdmin"] = "Administrator ✓",
            ["TrayHeader"] = "External Drives ที่เชื่อมต่ออยู่",
            ["TrayNoDrives"] = "  (ไม่พบ External HDD / USB)",
            ["TrayOpen"] = "เปิดหน้าต่าง SafeEject",
            ["TrayRefresh"] = "รีเฟรชรายการไดรฟ์",
            ["TrayStartup"] = "เปิดอัตโนมัติตอนบูต Windows",
            ["TrayExit"] = "ออกจากโปรแกรม",
            ["InlineBlockerHeader"] = "โปรเซสที่กำลังใช้งานไดรฟ์นี้อยู่",
            ["DeepUnlockTooltip"] = "ขอสิทธิ์ Admin (UAC) เฉพาะครั้งนี้ เพื่อ Flush Cache → Dismount → Offline ชั่วคราว → ถอดฮาร์ดแวร์อย่างปลอดภัย",
            ["StatusScanning"] = "กำลังสแกนหาตัวล็อกบน {0} ...",
            ["StatusEjecting"] = "กำลังถอด {0} อย่างปลอดภัย ...",
            ["StatusDeepUnlocking"] = "กำลังรันโหมดปลดล็อกเชิงลึก (Admin) สำหรับ {0} ...",
            ["StatusClosing"] = "กำลังปิดโปรเซสที่เลือก ...",
            ["StatusFoundDisks"] = "พบ External Disk {0} ลูก • อัปเดต {1}",
            ["StatusNoDisks"] = "ไม่พบ External HDD / USB ที่เชื่อมต่ออยู่",
            ["StatusNoLocks"] = "ไม่พบโปรเซสล็อกบน {0} — พร้อม Eject อย่างปลอดภัย",
            ["StatusEjectSuccess"] = "ถอด \"{0}\" ({1}) ออกอย่างปลอดภัยแล้ว — สามารถดึงสาย USB ออกได้",
            ["StatusBlockedCount"] = "พบ {0} โปรเซสกำลังใช้งาน {1} อยู่ เลือกรายการที่จะปิดหรือกดปลดล็อกเชิงลึก (Admin)",
            ["StatusSystemOnlyBlock"] = "ไม่มีแอปผู้ใช้ค้างอยู่ แต่ระบบ/แอนตี้ไวรัส ({0}) ถือ {1} ค้างไว้ กด \"ปลดล็อกเชิงลึก & Eject (Admin)\" เพื่อปลดได้อย่างปลอดภัย",
            ["StatusVetoGeneric"] = "Windows ปฏิเสธการถอด ({0}) แนะนำให้กด \"ปลดล็อกเชิงลึก & Eject (Admin)\"",
            ["ConfirmDeepUnlockTitle"] = "ยืนยันปลดล็อกเชิงลึก & Eject (Admin)",
            ["ConfirmDeepUnlockBody"] = "ระบบจะขอสิทธิ์ Administrator (UAC) เฉพาะครั้งนี้เพื่อ:\n1. Flush Write Cache ทั้งหมดลง \"{0}\"\n2. Dismount และ Offline {1} ชั่วคราว (ปลดล็อก System/แอนตี้ไวรัส)\n3. สั่ง Hardware Safe Eject ให้หัวอ่าน HDD จอดเก็บ\n\nปลอดภัยหากไม่มีการคัดลอกไฟล์ค้างอยู่ ต้องการดำเนินการต่อหรือไม่?",
            ["CatUserApp"] = "แอปทั่วไป",
            ["CatExplorerHelper"] = "Explorer Helper (ปลอดภัย)",
            ["CatExplorer"] = "หน้าต่าง Explorer",
            ["CatService"] = "Windows Service",
            ["CatSecurity"] = "แอนตี้ไวรัส (ปิดไม่ได้)",
            ["CatSystem"] = "ระบบ (ห้ามปิด)",
            ["HintUserApp"] = "ส่งคำสั่งปิดหน้าต่างอย่างสุภาพก่อนยุติโปรเซส",
            ["HintExplorerHelper"] = "โปรเซสย่อยของ Explorer (/factory) ปิดได้โดยไม่กระทบ Taskbar",
            ["HintExplorer"] = "ปิดเฉพาะหน้าต่าง File Explorer ที่เปิดไดรฟ์นี้อยู่ (ไม่ปิด Taskbar)",
            ["HintService"] = "เซอร์วิสเบื้องหลังของ Windows (เช่น Thumbnail / Indexer)",
            ["HintSecurity"] = "แอนตี้ไวรัสป้องกันตัวเองไม่สามารถสั่งปิดได้ — กด \"ปลดล็อกเชิงลึก & Eject (Admin)\" แทน",
            ["HintSystem"] = "Windows Kernel (PID 4) ห้ามสั่งปิด — กด \"ปลดล็อกเชิงลึก & Eject (Admin)\" แทน",
            ["SpaceFormat"] = "ว่าง {0} / {1} ({2})",
            ["PartitionsSingle"] = "1 Partition",
            ["PartitionsMulti"] = "{0} Partitions",
            ["AlreadyRunning"] = "SafeEject กำลังทำงานอยู่ใน System Tray (มุมขวาล่าง) แล้วครับ",
            ["TraySuccessTitle"] = "ถอดอุปกรณ์อย่างปลอดภัยแล้ว",
            ["MsixStartupOpened"] = "เปิดหน้า Windows Startup Apps ให้แล้ว — สามารถกดเปิด/ปิด SafeEject ที่นั่นได้เลย"
        },
        ["ja"] = new()
        {
            ["AppTitle"] = "SafeEject",
            ["AppSubtitle"] = "外付けHDDをワンクリックで安全に取り外し • マルチパーティション対応 • ロック検出",
            ["BtnRefresh"] = "更新",
            ["BtnHideToTray"] = "トレイへ",
            ["BtnEject"] = "取り外し",
            ["BtnScan"] = "ロック確認",
            ["BtnCloseAndEject"] = "選択を閉じて取り外し",
            ["BtnDeepUnlock"] = "強制安全取り外し (管理者)",
            ["BtnRescan"] = "再スキャン",
            ["BtnDismiss"] = "閉じる",
            ["ChkRunAtStartup"] = "Windows起動時に開始",
            ["EmptyTitle"] = "外付けドライブが接続されていません",
            ["EmptySubtitle"] = "USBドライブや外付けHDDを接続すると自動で表示されます。システムドライブ (C:) は常に保護されます。",
            ["FooterReady"] = "準備完了 — ウィンドウを閉じてもシステムトレイで待機します",
            ["ModeStandard"] = "標準モード",
            ["ModeAdmin"] = "管理者 ✓",
            ["TrayHeader"] = "接続中の外付けドライブ",
            ["TrayNoDrives"] = "  (外付けドライブなし)",
            ["TrayOpen"] = "SafeEject を開く",
            ["TrayRefresh"] = "ドライブ一覧を更新",
            ["TrayStartup"] = "Windows起動時に開始",
            ["TrayExit"] = "終了",
            ["InlineBlockerHeader"] = "このドライブを使用中のプロセス",
            ["DeepUnlockTooltip"] = "管理者権限(UAC)でキャッシュをフラッシュし、ボリュームを安全にマウント解除して取り外します。",
            ["StatusScanning"] = "{0} のロックをスキャン中...",
            ["StatusEjecting"] = "{0} を安全に取り外し中...",
            ["StatusDeepUnlocking"] = "{0} を管理者モードで安全に取り外し中...",
            ["StatusClosing"] = "選択したプロセスを終了中...",
            ["StatusFoundDisks"] = "{0} 台の外付けドライブを検出 • {1}",
            ["StatusNoDisks"] = "外付けドライブが接続されていません",
            ["StatusNoLocks"] = "{0} をロック中のプロセスはありません — 安全に取り外せます",
            ["StatusEjectSuccess"] = "「{0}」({1}) を安全に取り外しました — USBケーブルを抜いても安全です。",
            ["StatusBlockedCount"] = "{0} 個のプロセスが {1} を使用中です。終了するか「強制安全取り外し (管理者)」をお試しください。",
            ["StatusSystemOnlyBlock"] = "ユーザーアプリは開いていませんが、システム/セキュリティ ({0}) が {1} を保持しています。「強制安全取り外し (管理者)」で安全に取り外せます。",
            ["StatusVetoGeneric"] = "Windows が取り外しを拒否しました ({0})。「強制安全取り外し (管理者)」をお試しください。",
            ["ConfirmDeepUnlockTitle"] = "強制安全取り外し (管理者) の確認",
            ["ConfirmDeepUnlockBody"] = "管理者権限 (UAC) を使用して以下を実行します:\n1. 「{0}」への書き込みキャッシュをすべてフラッシュ\n2. {1} をマウント解除・一時オフライン化\n3. ハードウェアの安全な取り外しを実行\n\nファイルコピー中でなければ安全です。続行しますか？",
            ["CatUserApp"] = "アプリ",
            ["CatExplorerHelper"] = "Explorer 補助 (安全)",
            ["CatExplorer"] = "エクスプローラー",
            ["CatService"] = "Windows サービス",
            ["CatSecurity"] = "セキュリティ (保護)",
            ["CatSystem"] = "システム (保護)",
            ["HintUserApp"] = "まず通常終了を試みてからプロセスを終了します。",
            ["HintExplorerHelper"] = "Explorer 補助プロセス (/factory) — タスクバーに影響せず閉じられます。",
            ["HintExplorer"] = "このドライブを開いているエクスプローラーのみ閉じます。",
            ["HintService"] = "バックグラウンドの Windows サービスです。",
            ["HintSecurity"] = "保護されたセキュリティソフトは終了できません。「強制安全取り外し (管理者)」をご利用ください。",
            ["HintSystem"] = "Windows カーネル (PID 4) は終了できません。「強制安全取り外し (管理者)」をご利用ください。",
            ["SpaceFormat"] = "空き {0} / {1} ({2})",
            ["PartitionsSingle"] = "1 パーティション",
            ["PartitionsMulti"] = "{0} パーティション",
            ["AlreadyRunning"] = "SafeEject は既にシステムトレイで起動しています。",
            ["TraySuccessTitle"] = "ハードウェアの安全な取り外し",
            ["MsixStartupOpened"] = "Windows のスタートアップ設定を開きました。SafeEject のオン/オフを切り替えられます。"
        },
        ["zh"] = new()
        {
            ["AppTitle"] = "SafeEject",
            ["AppSubtitle"] = "一键安全弹出移动硬盘 • 支持多分区 • 深度占用检测",
            ["BtnRefresh"] = "刷新",
            ["BtnHideToTray"] = "托盘",
            ["BtnEject"] = "安全弹出",
            ["BtnScan"] = "检测占用",
            ["BtnCloseAndEject"] = "关闭所选并弹出",
            ["BtnDeepUnlock"] = "深度解锁并弹出 (管理员)",
            ["BtnRescan"] = "重新扫描",
            ["BtnDismiss"] = "收起",
            ["ChkRunAtStartup"] = "开机自动启动",
            ["EmptyTitle"] = "未检测到外接硬盘或 U 盘",
            ["EmptySubtitle"] = "插入移动硬盘后将自动显示。系统盘 (C:) 始终受到保护，不会被误弹出。",
            ["FooterReady"] = "就绪 — 关闭窗口后 SafeEject 将最小化到系统托盘",
            ["ModeStandard"] = "标准模式",
            ["ModeAdmin"] = "管理员 ✓",
            ["TrayHeader"] = "已连接的外接设备",
            ["TrayNoDrives"] = "  (未发现外接设备)",
            ["TrayOpen"] = "打开 SafeEject",
            ["TrayRefresh"] = "刷新设备列表",
            ["TrayStartup"] = "开机自动启动",
            ["TrayExit"] = "退出",
            ["InlineBlockerHeader"] = "正在占用此驱动器的进程",
            ["DeepUnlockTooltip"] = "请求管理员权限 (UAC)，刷新写入缓存、卸载卷并安全弹出硬件。",
            ["StatusScanning"] = "正在扫描 {0} 的占用进程...",
            ["StatusEjecting"] = "正在安全弹出 {0}...",
            ["StatusDeepUnlocking"] = "正在使用管理员深度解锁弹出 {0}...",
            ["StatusClosing"] = "正在关闭所选进程...",
            ["StatusFoundDisks"] = "已检测到 {0} 个外接硬盘 • 更新于 {1}",
            ["StatusNoDisks"] = "未检测到外接硬盘或 U 盘",
            ["StatusNoLocks"] = "未发现占用 {0} 的进程 — 可以安全弹出",
            ["StatusEjectSuccess"] = "已安全弹出 \"{0}\" ({1}) — 现在可以拔出 USB 数据线。",
            ["StatusBlockedCount"] = "发现 {0} 个进程正在占用 {1}，请选择关闭或使用「深度解锁并弹出 (管理员)」。",
            ["StatusSystemOnlyBlock"] = "无用户程序占用，但系统/杀毒软件 ({0}) 仍持有 {1}。点击「深度解锁并弹出 (管理员)」即可安全弹出。",
            ["StatusVetoGeneric"] = "Windows 拒绝弹出 ({0})，建议使用「深度解锁并弹出 (管理员)」。",
            ["ConfirmDeepUnlockTitle"] = "确认深度解锁并弹出 (管理员)",
            ["ConfirmDeepUnlockBody"] = "将请求管理员权限 (UAC) 执行以下安全步骤：\n1. 将所有写入缓存刷新至 \"{0}\"\n2. 卸载卷并临时脱机 {1}（释放系统/杀毒占用）\n3. 执行硬件安全弹出使磁头归位\n\n只要当前没有正在复制文件即完全安全，是否继续？",
            ["CatUserApp"] = "应用程序",
            ["CatExplorerHelper"] = "资源管理器辅助 (安全)",
            ["CatExplorer"] = "资源管理器窗口",
            ["CatService"] = "Windows 服务",
            ["CatSecurity"] = "杀毒软件 (受保护)",
            ["CatSystem"] = "系统核心 (禁止关闭)",
            ["HintUserApp"] = "将先尝试正常关闭窗口，无响应后再结束进程。",
            ["HintExplorerHelper"] = "资源管理器子进程 (/factory)，关闭不影响任务栏。",
            ["HintExplorer"] = "仅关闭打开此驱动器的文件夹窗口，不影响任务栏。",
            ["HintService"] = "Windows 后台服务（如缩略图缓存 / 索引服务）。",
            ["HintSecurity"] = "受保护的杀毒服务无法直接结束 — 请点击「深度解锁并弹出 (管理员)」。",
            ["HintSystem"] = "Windows 系统内核 (PID 4) 不可关闭 — 请点击「深度解锁并弹出 (管理员)」。",
            ["SpaceFormat"] = "可用 {0} / 共 {1} ({2})",
            ["PartitionsSingle"] = "1 个分区",
            ["PartitionsMulti"] = "{0} 个分区",
            ["AlreadyRunning"] = "SafeEject 已在系统托盘中运行。",
            ["TraySuccessTitle"] = "可以安全移除硬件",
            ["MsixStartupOpened"] = "已打开 Windows 启动应用设置，可在其中开启或关闭 SafeEject。"
        }
    };
}
