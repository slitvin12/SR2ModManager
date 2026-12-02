// Model.cs — состояние окна: моды, выбор пользователя, журнал игры, статусы и проблемы.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using SR2ModManager.Core;

namespace SR2ModManager.Launcher;

internal sealed class Model
{
    public ModStore Store;
    public ManagerConfig Cfg = new();
    public List<ModEntry> Mods = new();
    public Dictionary<string, bool> Sel = new(StringComparer.OrdinalIgnoreCase);
    public MelonLogInfo? Log;
    public PendingChanges? Pending;
    public bool GameRunning;
    public DateTime? GameStarted;
    public string PluginVersion = "";   // версия установленного плагина в игре ("" — нет)
    public bool PluginStaged;           // новая версия ждёт закрытия игры
    public List<string> Warnings = new();

    // ── каталог: найденное в Библиотеке, «Загрузках» и своих папках
    public List<ModEntry> Found = new();         // все найденные файлы модов
    public List<ModEntry> Available = new();     // из них не установленные (по одной лучшей копии)
    public Dictionary<string, UpdateInfo> Updates = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<BackupInfo>> Stored = new(StringComparer.OrdinalIgnoreCase);
    public bool CatalogBusy;
    public DateTime CatalogAt;

    // ── совместимость: окружение (MelonLoader, Unity, .NET, библиотеки) и проверка модов (в фоне)
    public LoaderEnv? Env;
    public CompatReport? Compat;
    public Dictionary<string, ModManifest>? Manifests;
    public bool CompatBusy;
    public string CompatKey = "";      // для каких включённых модов посчитан отчёт

    public int StateVersion { get; private set; }

    private List<ModEntry>? _indexedMods, _indexedAvail;
    private int _indexedModsCount = -1, _indexedAvailCount = -1;
    private readonly Dictionary<string, ModEntry> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModEntry> _availById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ModEntry>> _usersOf = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<ModEntry> EmptyMods = new();

    private readonly Dictionary<string, List<CompatIssue>> _compatBadgesCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CompatLevel> _compatWorstCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Badge, string Text, Tone Tone)>> _problemDetailsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Text, Tone Tone)>> _baseProblemsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Text, Tone Tone)>> _problemsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _hasProblemCache = new(StringComparer.OrdinalIgnoreCase);

    public Model(ModStore store) { Store = store; }

    private void EnsureIndex()
    {
        if (ReferenceEquals(_indexedMods, Mods) && _indexedModsCount == Mods.Count
            && ReferenceEquals(_indexedAvail, Available) && _indexedAvailCount == Available.Count)
            return;
        _indexedMods = Mods;
        _indexedModsCount = Mods.Count;
        _indexedAvail = Available;
        _indexedAvailCount = Available.Count;
        _byId.Clear();
        _usersOf.Clear();
        foreach (var m in Mods)
        {
            _byId.TryAdd(m.Id, m);
            foreach (var d in m.DependsOn)
            {
                if (!_usersOf.TryGetValue(d, out var u)) _usersOf[d] = u = new List<ModEntry>();
                u.Add(m);
            }
        }
        _availById.Clear();
        foreach (var a in Available) _availById.TryAdd(a.Id, a);
    }

    public void InvalidateDerived()
    {
        StateVersion++;
        _compatBadgesCache.Clear();
        _compatWorstCache.Clear();
        _problemDetailsCache.Clear();
        _baseProblemsCache.Clear();
        _problemsCache.Clear();
        _hasProblemCache.Clear();
    }

    public List<CompatIssue> CompatFor(ModEntry m) => Compat == null || m.Available ? CompatReport.None : Compat.For(m.Id);
    /// Предупреждения и ошибки совместимости — метки на карточке (сведения — только в подробностях).
    public List<CompatIssue> CompatBadges(ModEntry m)
    {
        if (m.Available || Compat == null) return CompatReport.None;
        if (_compatBadgesCache.TryGetValue(m.Id, out var c)) return c;
        var src = CompatFor(m);
        if (src.Count == 0) return _compatBadgesCache[m.Id] = CompatReport.None;
        var res = new List<CompatIssue>();
        foreach (var i in src) if (i.Level >= CompatLevel.Warning) res.Add(i);
        return _compatBadgesCache[m.Id] = res;
    }
    public CompatLevel CompatWorst(ModEntry m)
    {
        if (m.Available || Compat == null) return CompatLevel.Ok;
        if (_compatWorstCache.TryGetValue(m.Id, out var c)) return c;
        var l = CompatFor(m);
        var w = CompatLevel.Ok;
        foreach (var i in l) if (i.Level > w) w = i.Level;
        return _compatWorstCache[m.Id] = w;
    }
    /// Зависимость — не мод, а библиотека, которая уже есть (UserLibs, MelonLoader, сборки игры).
    public bool IsKnownLib(string name) => Env != null && Env.Known.ContainsKey(name);

    public bool On(string id) => Sel.TryGetValue(id, out var v) && v;
    public bool IsChanged(ModEntry m) => On(m.Id) != m.Enabled;
    public int ChangeCount => Mods.Count(IsChanged);
    public int OnCount => Mods.Count(m => On(m.Id));
    public ModEntry? Find(string? id) { if (id == null) return null; EnsureIndex(); return _byId.TryGetValue(id, out var m) ? m : null; }
    /// Установленный или доступный (из каталога) мод.
    public ModEntry? FindAny(string? id) { if (id == null) return null; EnsureIndex(); return _byId.TryGetValue(id, out var m) ? m : (_availById.TryGetValue(id, out var a) ? a : null); }
    public UpdateInfo? UpdateFor(ModEntry m) => !m.Available && Updates.TryGetValue(m.Id, out var u) ? u : null;
    public bool HasUpdate(ModEntry m) => UpdateFor(m) != null;

    /// Пересчитать доступные и обновления по последнему скану каталога (без диска).
    public void RecomputeCatalog()
    {
        Available = SR2ModManager.Core.Catalog.AvailableOnly(Mods, Found, Cfg);
        Updates = SR2ModManager.Core.Catalog.FindUpdates(Mods, Found, Stored, Log);
        // новые версии на Nexus Mods и GitHub — если на диске (каталог, старые копии) ничего новее нет
        if (OnlineUpdate != null)
            foreach (var m in Mods)
            {
                if (Updates.TryGetValue(m.Id, out var have) && have.CanInstall) continue;
                UpdateInfo? u = null;
                try { u = OnlineUpdate(m); } catch { }
                if (u != null) Updates[m.Id] = u;
            }
        InvalidateDerived();
    }

    /// Новая версия мода в интернете (окно «Моды из интернета» подставляет сюда свой поиск).
    public Func<ModEntry, UpdateInfo?>? OnlineUpdate;
    public string NameOf(string id) => Find(id)?.DisplayName ?? id;
    public List<ModEntry> UsersOf(ModEntry m) { EnsureIndex(); return _usersOf.TryGetValue(m.Id, out var u) ? u : EmptyMods; }
    public ModLogStats? LogFor(ModEntry m) => Log?.For(m.Id);

    public Dictionary<string, bool> CurrentOnDisk() => MapUtil.ToMap(Mods, m => m.Id, m => m.Enabled);

    /// Короткие метки проблем мода, включая совместимость (пустой список — всё хорошо).
    public List<(string Text, Tone Tone)> Problems(ModEntry m)
    {
        if (m.Available) return new List<(string Text, Tone Tone)>();
        if (_problemsCache.TryGetValue(m.Id, out var c)) return c;
        var bp = BaseProblems(m);
        var cb = CompatBadges(m);
        var p = new List<(string Text, Tone Tone)>(bp.Count + cb.Count);
        p.AddRange(bp);
        foreach (var i in cb) p.Add((i.Badge, i.Level == CompatLevel.Error ? Tone.Error : Tone.Warn));
        return _problemsCache[m.Id] = p;
    }

    /// Проблемы без совместимости: не читается, зависимости, конфликты, копии, ошибки в журнале.
    public List<(string Text, Tone Tone)> BaseProblems(ModEntry m)
    {
        if (m.Available) return new List<(string Text, Tone Tone)>();
        if (_baseProblemsCache.TryGetValue(m.Id, out var c)) return c;
        var pd = ProblemDetails(m);
        var res = new List<(string Text, Tone Tone)>(pd.Count);
        foreach (var p in pd) res.Add((p.Badge, p.Tone));
        return _baseProblemsCache[m.Id] = res;
    }

    /// То же с пояснением — для вкладки «Проблемы»: короткая метка (как на карточке), что не так и что сделать.
    public List<(string Badge, string Text, Tone Tone)> ProblemDetails(ModEntry m)
    {
        if (m.Available) return new List<(string, string, Tone)>();
        if (_problemDetailsCache.TryGetValue(m.Id, out var cached)) return cached;
        var p = new List<(string, string, Tone)>();
        if (!m.Readable) p.Add(("не читается как мод", "Файл не удалось прочитать как .NET-сборку — скорее всего, это не мод MelonLoader.", Tone.Error));
        if (On(m.Id))
            foreach (var d in m.DependsOn)
            {
                var dm = Find(d);
                if (dm == null)
                {
                    if (IsKnownLib(d)) continue;
                    bool found = FindAny(d) != null;
                    p.Add(($"нет «{d}»", $"Нужен «{d}», но такого мода нет в папке Mods" + (found ? " — он есть среди доступных, его можно установить." : "."), Tone.Error));
                }
                else if (!On(dm.Id)) p.Add(($"нужен {dm.DisplayName}", $"Нужен {dm.DisplayName}, но он выключен — без него мод не заработает.", Tone.Error));
            }
        foreach (var pair in Cfg.Conflicts)
            if (pair.Count >= 2 && pair.Contains(m.Id, StringComparer.OrdinalIgnoreCase) && pair.All(On))
            {
                var others = pair.Where(x => !x.Equals(m.Id, StringComparison.OrdinalIgnoreCase)).Select(NameOf);
                p.Add(("конфликт", "Не работает вместе с " + string.Join(", ", others) + " (список «conflicts» в profiles.json) — оставьте включённым что-то одно.", Tone.Error));
            }
        if (m.DuplicateInDisabled) p.Add(("копия в Disabled", "В Mods\\Disabled лежит ещё одна (старая) копия этого файла — игра загружает только копию из Mods.", Tone.Warn));
        var ls = LogFor(m);
        if (ls != null && ls.Errors > 0)
            p.Add((ls.Errors + " " + Theme.Plural(ls.Errors, "ошибка", "ошибки", "ошибок") + " в логе",
                "В журнале прошлого запуска " + Theme.Count(ls.Errors, "ошибка", "ошибки", "ошибок") + (ls.LastError.Length > 0 ? ", последняя: " + OneLine(ls.LastError) : "") + " — см. вкладку «Журнал игры».", Tone.Error));
        return _problemDetailsCache[m.Id] = p;
    }

    private static string OneLine(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 160 ? s.Substring(0, 160) + "…" : s;
    }

    public bool HasProblem(ModEntry m)
    {
        if (m.Available) return false;
        if (_hasProblemCache.TryGetValue(m.Id, out var c)) return c;
        return _hasProblemCache[m.Id] = Problems(m).Count > 0;
    }

    /// Статус мода для капсулы справа.
    public (string Text, Color Bg, Color Fg, string Tip) Status(ModEntry m)
    {
        if (m.Available)
            return ("доступен", Theme.BlueTint, Theme.BlueText, $"Не установлен — найден в «{m.SourceLabel}»: {System.IO.Path.GetFileName(m.Path)}. Enter — установить.");
        bool want = On(m.Id), cur = m.Enabled;
        if (!m.Readable) return ("не читается", Theme.CoralTint, Theme.CoralText, "Файл не удалось прочитать как .NET-сборку — возможно, это не мод MelonLoader.");
        if (want && !cur) return ("включится", Theme.BlueTint, Theme.BlueText, GameRunning ? "Включится при следующем запуске игры" : "Включится после «Применить» или «Играть»");
        if (!want && cur) return ("выключится", Theme.OrangeTint, Theme.OrangeText, GameRunning ? "Выключится при следующем запуске игры" : "Выключится после «Применить» или «Играть»");
        if (!want) return ("выключен", Theme.Beige, Theme.NavySoft, "Лежит в Mods\\Disabled — игра его не загружает");
        if (GameRunning && Log != null)
        {
            if (Log.WasLoaded(m.Id)) return ("работает", Theme.Teal, Color.White, "Загружен в запущенную игру");
            return ("не загружен", Theme.OrangeTint, Theme.OrangeText, "Включён, но в журнале текущей игры его загрузки нет — появился после запуска или не загрузился");
        }
        var err = CompatFor(m).FirstOrDefault(i => i.Level == CompatLevel.Error);
        if (err != null) return ("не загрузится", Theme.CoralTint, Theme.CoralText, "Включён, но проверка совместимости нашла ошибку: " + err.Title + ". Подробности — внизу, во вкладке «Детали», раздел «Совместимость».");
        return ("включён", Theme.TealTint, Theme.TealText, "Лежит в Mods — загрузится при запуске игры");
    }

    /// Цвет полоски слева у карточки.
    public Color Accent(ModEntry m)
    {
        if (m.Available) return Theme.Blue;
        if (!m.Readable) return Theme.Coral;
        bool want = On(m.Id);
        if (want != m.Enabled) return want ? Theme.Blue : Theme.Orange;
        if (want && CompatWorst(m) == CompatLevel.Error) return Theme.Coral;
        return want ? Theme.Teal : Theme.LineDark;
    }
}


