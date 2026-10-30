#nullable disable
// KnownMods.cs — справочник модов Slime Rancher 2 с Nexus Mods (nexusmods.com/slimerancher2) и трёх модов с официальной
// поддержкой в Ranching Together (github.com/pyeight/SlimeRancher2Multiplayer, SR2MP/Shared/ModSupport).
// Узнаём мод по имени из MelonInfo или имени сборки (без учёта регистра, пробелов и знаков): ссылка на страницу
// Nexus, если автор её не указал, и факты для подробностей. «Проверен с Creator Toolkit» — хуки сверены по исходникам
// или IL релизной DLL. Только данные и поиск, без сети.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SR2ModManager.Core;

public sealed class KnownMod
{
    public int NexusId;
    public string Name = "";
    public string Author = "";
    public string[] Aliases = Array.Empty<string>();  // MelonInfo / имя сборки / id Starlight, если отличаются от имени на Nexus
    public bool RanchingTogether;                    // «Official Mod Support» в Ranching Together
    public string CreatorToolkit = "";               // итог проверки с Creator Toolkit; "" — не проверялся (нет исходников и DLL)
    public string Note = "";                        // не мод MelonLoader, библиотека и т. п.
    public string Url => "https://www.nexusmods.com/slimerancher2/mods/" + NexusId;
    /// Короткое описание по-русски — по странице мода на Nexus (для модов, у которых в DLL описания нет).
    public string Desc => KnownMods.DescriptionOf(NexusId);
}

public static class KnownMods
{
    private const string NoShared = "общих хуков нет";

    private static KnownMod M(int id, string name, string author, string ct = "", bool rt = false, string note = "", params string[] aliases) =>
        new() { NexusId = id, Name = name, Author = author, CreatorToolkit = ct, RanchingTogether = rt, Note = note, Aliases = aliases };

    public static readonly IReadOnlyList<KnownMod> All = new[]
    {
        M(5, "Growable Moondew Nectar", "Atmudia", NoShared),
        M(7, "Continuous Sprint", "Ludovix2812", NoShared),
        M(9, "TarrFireSlime", "FhpSlime", NoShared, aliases: new[] { "焦油史莱姆" }),
        M(12, "Rich Presence Mod", "Atmudia", NoShared),
        M(14, "Cube Slimes", "MegaPiggy", "общий TimeDirector.Update (постфикс) — совместимо, хуки Creator Toolkit кооперативные"),
        M(16, "Glue Slimes", "YLohkuhl", NoShared, aliases: new[] { "GlueSlime" }),
        M(18, "Enhanced Plorts", "YLohkuhl", NoShared),
        M(25, "Infinite Energy", "GoldTarrRancher", "общий PlayerDeathHandler.OnDeath (постфикс) — совместимо, хуки Creator Toolkit кооперативные"),
        M(28, "Scuttle Bugs Begone", "MysteriousAeon and Atmudia", NoShared, aliases: new[] { "ScuttleBugsBegone_.NET6.0" }),
        M(31, "More Languages", "Atmudia", NoShared, aliases: new[] { "MoreLanguagesMod" }),
        M(42, "More Vaccables", "Atmudia", "«Заполнить» и автопополнение следуют лимиту слота этого мода", aliases: new[] { "MoreVaccablesMod" }),
        M(45, "Vacuum Modifications", "BreadCh4n", "«Заполнить» и автопополнение следуют лимиту слота этого мода", true),
        M(50, "Cotton Library (CORE MOD)", "PinkTarr", NoShared, note: "библиотека для других модов", aliases: new[] { "CottonLibrary" }),
        M(52, "More Yolky Slimes", "markekraus", NoShared),
        M(53, "BepInEx for Slime Rancher 2", "BepInEx team", note: "другой загрузчик (BepInEx) — не ставьте его вместе с MelonLoader", aliases: new[] { "BepInEx" }),
        M(57, "Infinite Health", "markekraus", "оба отменяют PlayerModel.LoseHealth — дублирует «Бессмертие», совместимо (CompatibleWith)"),
        M(59, "Pop All Gordos", "markekraus", NoShared),
        M(60, "Starlight (formerly SR2E)", "ThatFinn", "общие хуки согласованы (CompatibleWith)", note: "фреймворк модов и расширений", aliases: new[] { "Starlight", "SR2E" }),
        M(61, "Unlock All Maps", "markekraus", NoShared),
        M(63, "Unlock All Ranch Expansions", "markekraus", NoShared),
        M(66, "SUNBEAR", "YLohkuhl", NoShared),
        M(68, "Walk On Water", "markekraus", NoShared),
        M(70, "Infinite AirNet", "ThatFinn", NoShared, aliases: new[] { "Infinity AirNet" }),
        M(71, "Skip Intro Sequence", "markekraus", NoShared),
        M(72, "More Slimefall", "YLohkuhl", NoShared),
        M(74, "Better Gadgets", "Alez", NoShared, aliases: new[] { "BetterFan" }),
        M(76, "Chknn Rancher 3", "Atmudia", NoShared, aliases: new[] { "ChknnRancher", "ChknnRancherMod" }),
        M(78, "Accelerator Things", "Lionmeow", NoShared),
        M(79, "Plot Hider", "Lionmeow", NoShared),
        M(82, "Custom Spawner Upgrade", "YLohkuhl", NoShared, aliases: new[] { "SpawnerUpgrade" }),
        M(96, "Resource - Treasure Pod Scanner Mod", "AlexanderR123", NoShared, aliases: new[] { "ResourceScannerMod" }),
        M(97, "Rubber Slimes (SR2 Remake)", "aureumapes", NoShared, aliases: new[] { "Rubber Slimes", "RubberSlimesSR2" }),
        M(98, "Dream Slimes - SR2 Remake", "aureumapes", NoShared, aliases: new[] { "Dream Slimes", "DreamSlimesSR2" }),
        M(106, "Italian translation", "TurinaR"),
        M(108, "Gadget Changes", "lizzerc", NoShared),
        M(109, "Keep A Single Piece Of Food In Feeders", "BreadCh4n", NoShared, aliases: new[] { "SingleFoodInFeeder" }),
        M(110, "Drone Changes", "BreadCh4n", NoShared),
        M(112, "Slime Modification", "shizophrenicgopher", NoShared, aliases: new[] { "Modify Slimes" }),
        M(113, "Shadow Rancher", "YLohkuhl", NoShared),
        M(115, "Interpolator", "PieKing1215", NoShared, aliases: new[] { "SR2Interpolator" }),
        M(117, "No Greenhouse", "ThatFinn", NoShared, aliases: new[] { "No House" }),
        M(118, "Multiplayer - Ranching Together", "Shark", "общие хуки согласованы (CompatibleWith), в коопе — правила MultiplayerPolicy", note: "мультиплеер (расширение Starlight)", aliases: new[] { "Ranching Together", "SR2MP" }),
        M(119, "Fov Changer", "huoyan1231", NoShared, aliases: new[] { "SR2FovChanger" }),
        M(121, "Cheat Table -- outdated", "Dark-SintrixTeam", note: "таблица Cheat Engine, не мод"),
        M(123, "Dynamic HUD", "DrParanoia", "общие PlayerState.Damage и SpendEnergy (постфиксы) — совместимо, «Скрыть HUD» работает через штатный флаг"),
        M(125, "PhosphorAlwaysActive", "PigPizza", NoShared),
        M(127, "Fix First Person Object Viewbob", "Brynzananas", NoShared),
        M(128, "Interpolate All Rigid Bodies", "Brynzananas", NoShared),
        M(129, "Remove Gadget Cooldown When Placed", "Brynzananas", NoShared),
        M(131, "Slime Rancher 2 Performance Suite (FPS Counter and Frame Limiter)", "Damian0O0", NoShared, aliases: new[] { "FPS Counter", "Background FPS Limiter" }),
        M(134, "Smooth Zoom", "DamianT0Zi0mal", NoShared),
        M(137, "Simple Crouch", "Damian0O0", NoShared),
        M(138, "Name Your Save", "Damiano", NoShared),
        M(141, "Radiant Chime", "Damian0O0", NoShared, aliases: new[] { "RadiantIndicator" }),
        M(145, "Ultimate Vacpack Overhaul", "Damian0O0", "общих хуков нет; «Заполнить» и автопополнение следуют лимиту слота этого мода", aliases: new[] { "UltimateVacpackOverhaul" }),
        M(147, "Pulse Vacuum", "Damian0O0", NoShared),
        M(153, "Rancher Minimap", "Contomo", NoShared),
        M(154, "SR2ESP", "pixiemays", NoShared),
        M(155, "Rancher's Titles", "Damian0O0", NoShared),
        M(156, "Classic Flashlight", "Damian0O0", NoShared),
        M(158, "Peculiar Slimes", "ThatFinn", NoShared),
        M(161, "Slimy Ranger (Google Translate Edition)", "ThatFinn", NoShared, aliases: new[] { "Slimy Ranger" }),
        M(162, "SR2 Gyro Aim", "FunkyBumbleton", NoShared),
        M(165, "Upgraded Linked Cannon", "ShadowSneak", NoShared, aliases: new[] { "Linked Cannon Upgrade" }),
        M(172, "Custom Ranch Builder", "alkaelarrogante1", NoShared),
        M(177, "Better Drones", "Shark", NoShared, true, aliases: new[] { "de.pyeight.betterdrones" }),
        M(179, "Placement Improvements", "Lunarsnail0", "размещение гаджетов Creator Toolkit идёт через штатный GadgetItem — правила этого мода действуют", true, aliases: new[] { "BuildImprovements", "nl.lunarsnail.buildimprovements" }),
        M(191, "Map Tweaks", "pmbroad", NoShared),
        M(193, "Slime rancher 2 Infinite energy mod", "cpajor", NoShared, aliases: new[] { "SR2_INF" }),
        M(197, "Slime Rancher 2 Thai language", "ooiiza123"),
    };

    // Описания — пересказ summary со страниц Nexus (api.nexusmods.com/v2/graphql, октябрь 2026). Показываются, если у мода
    // нет своего AssemblyDescription и пользователь не написал своё в profiles.json → «descriptions».
    private static readonly Dictionary<int, string> RuDesc = new()
    {
        [5] = "Нектар лунной росы (Moondew Nectar) можно выращивать на грядке.",
        [7] = "Бег больше не сбрасывается, когда падаешь с любой высоты.",
        [9] = "Огненный тарр-слайм. Автор называет мод тестовым.",
        [12] = "Статус в Discord: показывает текущую зону и игровой день, как в первой Slime Rancher.",
        [14] = "Все слаймы получают кубическую модель. Гордо и плорты не меняются.",
        [16] = "Новый слайм — клеевой (Glue Slime).",
        [18] = "Новый вид плортов большинства слаймов: каждый плорт похож на своего слайма.",
        [25] = "Бесконечная энергия.",
        [28] = "Отключает жуков-скаттлбагов: их больше не видно, а куры растут быстрее, просто поедая траву.",
        [31] = "Добавляет польский, чешский и турецкий языки.",
        [42] = "Можно засасывать золотых, удачливых и тарр-слаймов, а ещё ящики — и они больше не убегают. Ларго можно хранить в силосах.",
        [45] = "Свои лимиты для вакпака и хранилищ: сколько чего помещается.",
        [50] = "Популярная библиотека для модов Slime Rancher 2 — нужна другим модам, сама по себе игру не меняет.",
        [52] = "Меняет шанс появления желтковых слаймов (Yolky) — больше или меньше.",
        [53] = "Другой загрузчик модов (BepInEx) для Slime Rancher 2.",
        [57] = "Бесконечное здоровье.",
        [59] = "Автоматически лопает всех гордо-слаймов.",
        [60] = "Консоль, меню модов, меню читов, команды и API для моддинга. Нужен многим модам, в том числе Ranching Together.",
        [61] = "Открывает все карты.",
        [63] = "Сразу открывает все расширения ранчо: The Den, The Archway, The Gully и The Tidepools.",
        [66] = "Новый слайм по мотивам малайского медведя (sun bear).",
        [68] = "Беатрикс может ходить по Слаймовому морю.",
        [70] = "Воздушные сети (AirNet) больше не ломаются.",
        [71] = "Пропускает вступление, когда начинаешь новое сохранение.",
        [72] = "Больше разнообразия в погоде «Слаймопад» — например, уровни.",
        [74] = "Улучшает вентилятор и ускоритель.",
        [76] = "Первоапрельская шутка: все слаймы в игре заменены курами.",
        [78] = "Новые ускорители для полной автоматизации — из них можно собрать настоящий конвейер.",
        [79] = "Скрывает участки ранчо, чтобы на их месте ставить декор и гаджеты вместо загонов.",
        [82] = "Новое улучшение загона — спавнер слаймов. Какие слаймы и сколько — задаётся в настройках мода.",
        [96] = "Показывает ресурсы, которые можно собрать, и капсулы с сокровищами. Сканер капсул по умолчанию выключен.",
        [97] = "Ремейк для SR2 классического мода Rubber Slimes — резиновые слаймы.",
        [98] = "Ремейк для SR2 мода Dream Slimes из первой части.",
        [106] = "Перевод игры на итальянский.",
        [108] = "Гаджеты без задержки после установки, связанные пушки выбрасывают быстрее и работают на любом расстоянии.",
        [109] = "В кормушках всегда остаётся одна порция еды.",
        [110] = "Настраиваемый минимальный заряд дронов и быстрый сбор и выгрузка (можно выключить).",
        [112] = "Позволяет менять параметры обычных слаймов игры.",
        [113] = "Теневых слаймов можно держать в загоне: на ранчо они не исчезают, едят и дают плорты. Вне ранчо всё как в обычной игре.",
        [115] = "Убирает дёрганое движение физических объектов при высоком FPS.",
        [117] = "Убирает теплицу из Оранжереи (Conservatory).",
        [118] = "Мультиплеер для Slime Rancher 2: можно играть на одном ранчо вместе с друзьями. Нужен Starlight.",
        [119] = "Свой угол обзора: больше 100 или точные значения вроде 91, а не только кратные 5.",
        [121] = "Таблица для Cheat Engine. Сам автор пишет, что она устарела.",
        [123] = "Интерфейс почти исчезает, когда не нужен, и на миг проявляется при уроне, лечении, трате энергии или смене слота.",
        [125] = "Фосфорные слаймы и их ларго не исчезают днём — активны круглые сутки.",
        [127] = "Покачивание предмета в руках от первого лица обновляется с частотой кадров, а не фиксированное число раз в секунду.",
        [128] = "Интерполирует все физические объекты: они движутся плавно с вашей частотой кадров.",
        [129] = "Убирает задержку после установки гаджета.",
        [131] = "Два лёгких мода на одной странице: счётчик FPS и ограничитель кадров. Можно поставить любой или оба.",
        [134] = "Зум в стиле OptiFine: зажмите клавишу (по умолчанию C), чтобы приблизить. Настраиваются клавиша, угол обзора и скорость, есть поддержка геймпадов.",
        [137] = "Добавляет приседание: плавная анимация, звук и много настроек.",
        [138] = "Возвращает из первой части возможность назвать сохранение.",
        [141] = "Звуковой сигнал, когда рядом сияющий (Radiant) слайм, и усиленное свечение — мимо не пройдёшь. Можно повысить шанс их появления.",
        [145] = "Дополнительные слоты вакпака, одинаковые предметы в нескольких слотах, свой объём слотов и запрет стрелять или засасывать в полные контейнеры.",
        [147] = "Улучшение Pulse Wave мгновенно засасывает предметы.",
        [153] = "Мини-карта на экране — помогает ориентироваться.",
        [154] = "Показывает сквозь стены капсулы с сокровищами, гордо, записи дронов и карты — линиями и подписями.",
        [155] = "Стильные надписи в духе RPG, когда входишь в новую локацию.",
        [156] = "Возвращает фонарик из первой части — удобно в пещерах и ночью.",
        [158] = "Добавляет 4 новых необычных слайма.",
        [161] = "Шуточный «перевод» игры через Google Translate — до полной неузнаваемости.",
        [162] = "Управление камерой гироскопом геймпада; подсказки кнопок при этом не ломаются.",
        [165] = "Связанные пушки без ограничения дальности и без задержки выброса.",
        [172] = "Строй загоны, грядки, курятники и силосы где угодно на карте: удобная установка и привязка, деформация травы, своя музыка по зонам, спавнеры.",
        [177] = "Дроны-исследователи по-настоящему подбирают предметы и добывают ресурсы, а не летают по случайным точкам.",
        [179] = "Гаджеты можно ставить где угодно: сквозь объекты, в воздухе, под землёй и на любом расстоянии.",
        [191] = "На карте видны неоткрытые капсулы с сокровищами и содержимое участков ранчо (слаймы в загонах, куры, грядки, силосы). Размер значков — клавиши [ и ].",
        [193] = "По-настоящему бесконечная энергия и неограниченная высота джетпака.",
        [197] = "Полный перевод игры на тайский.",
    };

    public static string DescriptionOf(int nexusId) => RuDesc.TryGetValue(nexusId, out var d) ? d : "";

    /// Русское описание с Nexus, если своего нет или оно не на русском (например, английское из DLL).
    public static string PreferRussian(string current, params string[] names)
    {
        if (!string.IsNullOrWhiteSpace(current))
            foreach (char c in current) if (c >= '\u0400' && c <= '\u04FF') return current;
        var km = Find(names);
        return km != null && km.Desc.Length > 0 ? km.Desc : (current ?? "");
    }

    /// «Vacuum Modifications», «VacuumModifications» и «vacuum-modifications» — один ключ.
    public static string Norm(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var b = new StringBuilder(s.Length);
        foreach (char c in s) if (char.IsLetterOrDigit(c)) b.Append(char.ToLowerInvariant(c));
        return b.ToString();
    }

    private static readonly Dictionary<string, KnownMod> ByKey = Build();

    private static Dictionary<string, KnownMod> Build()
    {
        var d = new Dictionary<string, KnownMod>(StringComparer.Ordinal);
        foreach (var k in All)
            foreach (var n in new[] { k.Name }.Concat(k.Aliases))
            {
                string key = Norm(n);
                if (key.Length > 0 && !d.ContainsKey(key)) d[key] = k;
            }
        return d;
    }

    /// По имени из MelonInfo, имени сборки или id Starlight (в таком порядке).
    public static KnownMod Find(params string[] names)
    {
        foreach (var n in names)
            if (ByKey.TryGetValue(Norm(n), out var k)) return k;
        return null;
    }

    /// Факты для подробностей: «Nexus Mods #45», «официальная поддержка в Ranching Together», «проверен с Creator Toolkit: …».
    public static List<string> Facts(KnownMod k)
    {
        var f = new List<string>();
        if (k == null) return f;
        f.Add("Nexus Mods #" + k.NexusId);
        if (k.Note.Length > 0) f.Add(k.Note);
        if (k.RanchingTogether) f.Add("официальная поддержка в Ranching Together");
        if (k.CreatorToolkit.Length > 0) f.Add("проверен с Creator Toolkit: " + k.CreatorToolkit);
        return f;
    }
}
