namespace Nocturne.Core.Models.V4;

/// <summary>
/// Whether the loop of an oref uploader was closed, from what the uploader reports of its own mode: Trio's
/// <c>openaps.dosingMode</c>, and the running mode AAPS sends as <c>pump.status.status</c>. Null for
/// anything else, which <see cref="ApsLoopCycle.IsLoopClosed"/> reads as closed only because no system is
/// known to have run open.
/// </summary>
/// <remarks>
/// AAPS sends the mode as the UI string of the phone's language (<c>TranslatorImpl.translate(RM.Mode)</c>), so
/// <see cref="AapsPumpStatuses"/> holds every shipped translation of each mode string, matched exactly:
/// a mode that is not listed is unknown, never closed. Taken from the <c>strings.xml</c> of AAPS's
/// <c>core/ui</c> and <c>core/interfaces</c> modules at commit 9c8787bc00cd6c82cdd8bce87135f9073fd05c6f.
/// Low glucose suspend is closed, as AAPS's own <c>RM.Mode.isClosedLoopOrLgs</c> counts it: the loop runs and
/// doses within a lower limit. Super bolus pauses the loop, so it is not. Trio's <c>lowGlucoseSuspend</c> is
/// closed for the same reason: the loop may lower or stop basal as its forecast calls for. Its
/// <c>basalTesting</c> only suspends for a low, so it is open.
/// </remarks>
public static class OrefClosedLoop
{
    public static IReadOnlyDictionary<string, bool> TrioDosingModes { get; } = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["closed"] = true,
        ["lowGlucoseSuspend"] = true,
        ["open"] = false,
        ["basalTesting"] = false,
    };

    public static bool? FromTrioDosingMode(string? mode) =>
        mode is not null && TrioDosingModes.TryGetValue(mode, out var closed) ? closed : null;

    public static bool? FromAapsPumpStatus(string? status) =>
        status is not null && AapsPumpStatuses.TryGetValue(status, out var closed) ? closed : null;

    private static readonly string[] ClosedLoop =
    [
        "Boucle Fermée",
        "Buclă închisă",
        "Closed Loop",
        "Closed loop",
        "Kapalı Döngü",
        "Lazo cerrado",
        "Llaç tancat",
        "Loop Fechado",
        "Loop chiuso",
        "Lukket loop",
        "Sluten loop",
        "Uzavretý okruh",
        "Uzavřená smyčka",
        "Uždaras ciklas",
        "Vòng lặp kín",
        "Zamknięta pętla",
        "Zatvorena petlja",
        "Zárt hurok",
        "Κλειστό Κύκλωμα",
        "Закрита петля",
        "Замкнутый цикл",
        "Затворен кръг",
        "לולאה סגורה",
        "حلقة مغلقة",
        "閉環",
        "闭环",
        "폐쇄 루프",
    ];

    private static readonly string[] LowGlucoseSuspend =
    [
        "Arrêt Glycémie Basse",
        "Düşük Glikoz Duraklatma (LGS)",
        "Felfüggesztés alacsony VC-nél",
        "Low Glucose Suspend",
        "Obustava pri niskoj glukozi (LGS)",
        "Ochrana pred nízkou glykémiou",
        "Ochrana před nízkou glykémií",
        "Paus vid lågt blodsocker",
        "Sospensione a glicemia bassa (LGS)",
        "Stabdymas esant žemai glikemijai",
        "Stop bij laag",
        "Stop ved lavt BS",
        "Stopp ved lavt BS",
        "Suspendare la glicemie scăzută",
        "Suspensió per glucèmia baixa (LGS)",
        "Suspensión por glucosa baja (LGS)",
        "Suspensão Glicose Baixa",
        "Suspensão por glicose baixa",
        "Tạm dừng khi BG Thấp",
        "Unterbrechung bei niedrigem BZ (LGS)",
        "Zawieszenie przy niskiej glikemii",
        "Zaštita od niske razine glukoze",
        "Αναστολή Χαμηλής Γλυκόζης",
        "Зупинка базалу при низькому ГК",
        "Приостановка помпы на низкой ГК",
        "Спиране на базал при ниска КЗ",
        "השהיה עקב ערך סוכר נמוך",
        "إيقاف الضخ عند انخفاض السكر",
        "低血糖暂停",
        "低血糖暫停(LGS)",
        "저혈당 주입 정지",
    ];

    private static readonly string[] OpenLoop =
    [
        "Atviras ciklas",
        "Açık Döngü",
        "Boucle Ouverte",
        "Buclă deschisă",
        "Lazo abierto",
        "Llaç obert",
        "Loop Aberto",
        "Loop aperto",
        "Nyílt hurok",
        "Open Loop",
        "Open loop",
        "Otevřená smyčka",
        "Otvorena petlja",
        "Otvorený okruh",
        "Otwarta pętla",
        "Vòng lặp mở",
        "Åbent loop",
        "Åpen loop",
        "Öppen loop",
        "Ανοιχτό Κύκλωμα",
        "Відкрита петля",
        "Отворен кръг",
        "Открытый цикл",
        "לולאה פתוחה",
        "حلقة مفتوحة",
        "开环",
        "開環",
        "개방 루프",
    ];

    private static readonly string[] DisabledLoop =
    [
        "Buclă dezactivată",
        "Deaktiveret loop",
        "Deaktivert loop",
        "Deaktivierter Loop",
        "Disabled loop",
        "Désactiver la boucle",
        "Döngü devre dışı",
        "Inaktiverad loop",
        "Išjungtas ciklas",
        "Lazo deshabilitado",
        "Llaç desactivat",
        "Loop desativado",
        "Loop disabilitato",
        "Loop letiltva",
        "Loop poistettu käytöstä",
        "Loop uitgeschakeld",
        "Petlja isključena",
        "Petlja onemogućena",
        "Pętla wyłączona",
        "Smyčka zakázána",
        "Uzavretý okruh deaktivovaný",
        "Đã tắt vòng lặp",
        "Κύκλωμα απενεργοποιημένο",
        "Изключен/забранен кръг",
        "Петля вимкнена",
        "Цикл отключен",
        "הלולאה מושבתת",
        "الحلقة معطلة",
        "循環停用",
        "禁用闭环",
        "비활성화된 루프",
    ];

    private static readonly string[] LoopSuspended =
    [
        "Buclă suspendată",
        "Ciklas sustabdytas",
        "Döngü askıya alındı",
        "La Boucle est suspendue",
        "Lazo suspendido",
        "Llaç suspès",
        "Loop felfüggesztve",
        "Loop keskeytetty",
        "Loop onderbroken",
        "Loop pausad",
        "Loop pauset",
        "Loop pausiert",
        "Loop sospeso",
        "Loop suspended",
        "Loop suspenderet",
        "Loop suspenso",
        "Petlja pauzirana",
        "Petlja suspendirana",
        "Pętla wstrzymana",
        "Smyčka pozastavena",
        "Uzavretý okruh pozastavený",
        "Vòng lặp đã tạm dừng",
        "Κύκλωμα σε αναστολή",
        "ЗЦ остановлен",
        "Кръг спрян",
        "Петля призупинена",
        "לולאה מושהית",
        "الحلقة معلّقة",
        "循環已暫停",
        "闭环暂停了",
        "루프 일시 중지됨",
    ];

    private static readonly string[] LoopSuspendedByDst =
    [
        "Boucle suspendue par le changement d'heure",
        "Bucla suspendată din cauza orei de vară",
        "Ciklas sustabdytas dėl laiko persukimo",
        "Döngü yaz saati değişikliği nedeniyle askıya alındı",
        "Lazo suspendido por DST (Horario de verano)",
        "Llaç suspès pel canvi d'horari d'estiu/hivern",
        "Loop felfüggesztve az óraátállítás miatt",
        "Loop keskeytetty kesäajan vuoksi",
        "Loop onderbroken voor zomer/wintertijd (DST)",
        "Loop pausad av DST (sommartid)",
        "Loop pauset pga. klokkeomstilling",
        "Loop sospeso per il cambio dell'ora legale",
        "Loop suspended by DST",
        "Loop suspenderet pga. sommertid",
        "Loop suspenso pela mudança de hora (DST)",
        "Loop suspenso pelo horário de verão",
        "Loop wegen Zeitumstellung pausiert",
        "Petlja pauzirana zbog promene vremena",
        "Petlja suspendirana zbog promjene vremena (DST)",
        "Pętla zawieszona przez zmianę czasu (na letni lub zimowy)",
        "Smyčka pozastavena kvůli změně času",
        "Uzavretý okruh pozastavený kvôli zmene času",
        "Vòng lặp bị tạm dừng do thay đổi múi giờ",
        "Το κύκλωμα ανεστάλη λόγω αλλαγής θερινής ώρας",
        "Кръгът е спрян поради смяна на времето",
        "Петлю призупинено через перехід на літній/зимовий час",
        "Цикл приостановлен при переходе времени",
        "הלולאה הושהתה עקב שינוי שעון קיץ",
        "تم تعليق الحلقة بسبب التوقيت الصيفي (DST)",
        "因夏令時間切換，循環已暫停",
        "循环因夏令时DST而暂停",
        "서머타임(DST)으로 루프 일시 중지됨",
    ];

    private static readonly string[] PumpSuspended =
    [
        "Bomba suspendida",
        "Bomba suspensa",
        "Bomba suspesa",
        "Bơm đã tạm ngưng",
        "Micro sospeso",
        "Pomp onderbroken",
        "Pompa askıya alındı",
        "Pompa sustabdyta",
        "Pompa wstrzymana",
        "Pompe suspendue",
        "Pompă suspendată",
        "Pump pausad",
        "Pump suspended",
        "Pumpa felfüggesztve",
        "Pumpa pauzirana",
        "Pumpa pozastavena",
        "Pumpa pozastavená",
        "Pumpa suspendirana",
        "Pumpe pauset",
        "Pumpe pausiert",
        "Pumpe sat på pause",
        "Pumppu keskeytetty",
        "Αντλία σε αναστολή",
        "Помпа призупинена",
        "Помпата е спряна",
        "Работа помпы приостановлена",
        "המשאבה מושהית",
        "المضخة معلقة",
        "幫浦已暫停",
        "泵已暂停",
        "펌프 일시 중지됨",
    ];

    private static readonly string[] PumpDisconnected =
    [
        "Bomba desconectada",
        "Bomba desconnectada",
        "Bomba desligada",
        "Bơm đã ngắt kết nối",
        "Micro disconnesso",
        "Pomp niet verbonden",
        "Pompa atjungta",
        "Pompa bağlantısı kesildi",
        "Pompa odłączona",
        "Pompe déconnectée",
        "Pompă deconectată",
        "Pump disconnected",
        "Pump frånkopplad",
        "Pumpa isključena",
        "Pumpa leválasztva",
        "Pumpa odpojena",
        "Pumpa odpojená",
        "Pumpa odspojena",
        "Pumpe afbrudt",
        "Pumpe frakoblet",
        "Pumppu irrotettu",
        "Verbindung zur Pumpe getrennt",
        "Αντλία αποσυνδεδεμένη",
        "Няма връзка с помпата",
        "Помпа отключена",
        "Помпу від'єднано",
        "המשאבה מנותקת",
        "المضخة مفصولة",
        "幫浦已中斷連線",
        "泵已断开",
        "펌프 연결 끊김",
    ];

    private static readonly string[] SuperBolus =
    [
        "Superbolo",
        "Superbolus",
        "Superbolusas",
        "Superbólus",
        "Szuperbólus",
        "Süperbolus",
        "Суперболус",
        "Суперболюс",
        "סופר בולוס",
        "الجرعة الفائقة",
        "超級注射",
        "超级大剂量Superbolus",
        "슈퍼 볼러스",
    ];

    /// <summary>The mode each string of <see cref="AapsPumpStatuses"/> names.</summary>
    public static IReadOnlyDictionary<string, AapsRunningMode> AapsRunningModes { get; } = new[]
    {
        (Strings: ClosedLoop, Mode: AapsRunningMode.ClosedLoop),
        (Strings: LowGlucoseSuspend, Mode: AapsRunningMode.LowGlucoseSuspend),
        (Strings: OpenLoop, Mode: AapsRunningMode.OpenLoop),
        (Strings: DisabledLoop, Mode: AapsRunningMode.LoopStopped),
        (Strings: LoopSuspended, Mode: AapsRunningMode.LoopStopped),
        (Strings: LoopSuspendedByDst, Mode: AapsRunningMode.LoopStopped),
        (Strings: PumpSuspended, Mode: AapsRunningMode.PumpSuspended),
        (Strings: PumpDisconnected, Mode: AapsRunningMode.PumpDisconnected),
        (Strings: SuperBolus, Mode: AapsRunningMode.LoopStopped),
    }.SelectMany(mode => mode.Strings.Select(text => (text, mode.Mode)))
        .ToDictionary(entry => entry.text, entry => entry.Mode, StringComparer.Ordinal);

    public static IReadOnlyDictionary<string, bool> AapsPumpStatuses { get; } = AapsRunningModes.ToDictionary(
        entry => entry.Key,
        entry => entry.Value is AapsRunningMode.ClosedLoop or AapsRunningMode.LowGlucoseSuspend,
        StringComparer.Ordinal);

    /// <summary>The mode an AAPS <c>pump.status.status</c> names; null when it is not listed.</summary>
    public static AapsRunningMode? AapsModeOf(string? status) =>
        status is not null && AapsRunningModes.TryGetValue(status, out var mode) ? mode : null;
}

/// <summary>What an AAPS running mode says the loop and the pump do.</summary>
public enum AapsRunningMode
{
    ClosedLoop,

    LowGlucoseSuspend,

    OpenLoop,

    /// <summary>The loop is disabled, suspended or paused by a super bolus, while the pump delivers.</summary>
    LoopStopped,

    PumpSuspended,

    PumpDisconnected,
}
