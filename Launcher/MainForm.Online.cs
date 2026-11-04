// MainForm.Online.cs — главное окно и интернет: окно «Моды из интернета», установка и обновление модов с Nexus Mods
// и GitHub, ссылки nxm://, обновление самого менеджера, возврат в окно после игры (значок в трее) и приём команд
// от второго запуска лаунчера (показать окно, установить файлы, ссылка nxm).
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SR2ModManager.Core;

namespace SR2ModManager.Launcher;

internal sealed partial class MainForm : IOnlineHost
{
    private OnlineHub? _hub;
    private OnlineForm? _onlineForm;
    private SelfUpdate? _selfUpdate;
    private bool _selfUpdateHidden, _selfUpdating;
    private string _selfUpdateProgress = "";
    private NotifyIcon? _tray;
    private bool _hiddenForGame, _gameSeenAfterLaunch;
    private DateTime _hiddenAt, _gameSeenAt;
    private readonly List<(OnlineMod Mod, OnlineFile File, DateTime At)> _browserWaits = new();
    private CancellationTokenSource? _onlineJob;
    private bool _onlineRefreshPending;

    /// Сигнал от второго запуска лаунчера (Program): показать окно и разобрать «входящие».
    public static EventWaitHandle? ShowSignal;
    public static string InboxPath(ModStore s) => Path.Combine(s.ConfigDir, "inbox.txt");

    private Task<OnlineHub?>? _hubLoad;

    private void InitOnline()
    {
        if (_render != null) return;
        // кэш списков, ключ Nexus (DPAPI) и источники модов читаются в фоне — первый кадр окна их не ждёт
        var store = _store;
        _hubLoad = Task.Run(() => { try { return OnlineHub.Instance ??= new OnlineHub(store); } catch { return (OnlineHub?)null; } });
        FormClosed += (_, _) =>
        {
            if (_hub != null) _hub.Changed -= OnHubChanged;
            _onlineJob?.Cancel();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        };
        if (ShowSignal != null)
        {
            var sig = ShowSignal;
            var t = new Thread(() =>
            {
                while (true)
                {
                    try { sig.WaitOne(); } catch { return; }
                    try { if (IsDisposed) return; BeginInvoke(new Action(ProcessInbox)); } catch { return; }
                }
            }) { IsBackground = true, Name = "show-signal" };
            t.Start();
        }
    }

    private void OnHubChanged()
    {
        if (IsDisposed || _hub == null || _hub.Loading) return;
        if (_onlineRefreshPending) return;
        _onlineRefreshPending = true;
        // несколько событий подряд (списки, подробности) — одна перерисовка
        BeginInvoke(new Action(() =>
        {
            _onlineRefreshPending = false;
            if (IsDisposed) return;
            _m.RecomputeCatalog();
            RefreshUi();
            ShowDetails(false);
        }));
    }

    /// После показа окна: списки модов (из кэша или сети), версии с GitHub, новая версия менеджера, ссылка nxm из запуска.
    /// Каталог готов (фоновая загрузка закончилась): подключить события и пересчитать «обновления».
    private async Task<bool> AttachHub()
    {
        if (_hub != null) return true;
        if (_hubLoad == null) return false;
        var hub = await _hubLoad;
        if (hub == null || IsDisposed) return false;
        if (_hub != null) return true;
        _hub = hub;
        _m.OnlineUpdate = m => _hub?.UpdateFor(m);
        _hub.Changed += OnHubChanged;
        _m.RecomputeCatalog();
        RefreshUi();
        return true;
    }

    private async void StartOnline()
    {
        if (!await AttachHub()) return;
        if (Program.UpdatedFrom != null)
        {
            string from = Program.UpdatedFrom;
            Program.UpdatedFrom = null;
            if (from == AppVersion)
                Toast(Tone.Warn, "Обновление менеджера не установилось — всё ещё v" + AppVersion + ". Скачайте установщик со страницы релиза.", ("Открыть релизы", () => Report(Shell.OpenLink("https://github.com/" + OnlineHub.SelfRepo + "/releases"))));
            else
                Toast(Tone.Ok, "Менеджер обновлён: v" + from + " → v" + AppVersion + ".", ("Что нового", () => Report(Shell.OpenLink("https://github.com/" + OnlineHub.SelfRepo + "/releases/latest"))));
        }
        if (Program.StartupNxm != null) { string u = Program.StartupNxm; Program.StartupNxm = null; HandleNxm(u); }
        ProcessInbox();
        try
        {
            await _hub!.Refresh(false, GitHubRepos);
            await _hub.RefreshInstalledVersions(_m.Mods);
        }
        catch { }
        if (IsDisposed) return;
        _m.RecomputeCatalog();
        RefreshUi();
        if (_ui.CheckUpdates) await CheckSelfUpdate(false);
    }

    // ───────── окно «Моды из интернета» ─────────

    private void OpenOnline(string? find = null, OnlineMod? mod = null)
    {
        if (_hub == null && _hubLoad is { IsCompleted: false }) { _ = AttachHub().ContinueWith(_ => BeginInvoke(new Action(() => OpenOnline(find, mod))), TaskScheduler.FromCurrentSynchronizationContext()); return; }
        if (_hub == null) { Toast(Tone.Error, "Интернет-каталог недоступен."); return; }
        if (_onlineForm == null || _onlineForm.IsDisposed)
        {
            _onlineForm = new OnlineForm(_hub, this);
            _onlineForm.FormClosed += (_, _) => { _onlineForm = null; Activate(); };
            _onlineForm.Show(this);
        }
        else
        {
            if (_onlineForm.WindowState == FormWindowState.Minimized) _onlineForm.WindowState = FormWindowState.Normal;
            _onlineForm.Activate();
        }
        if (mod != null) _onlineForm.ShowMod(mod);
        else if (!string.IsNullOrEmpty(find)) _onlineForm.Find(find);
    }

    /// «Найти в интернете» для мода из списка: его страница, если она известна, иначе поиск по названию.
    private void FindOnline(ModEntry m)
    {
        var om = _hub?.Match(m);
        if (om != null && _hub!.All.Any(x => x.Key == om.Key)) OpenOnline(null, om);
        else OpenOnline(m.DisplayName);
    }

    IReadOnlyList<ModEntry> IOnlineHost.InstalledMods => _m.Mods;
    public List<string> GitHubRepos => new(_ui.GitHubRepos ?? new List<string>());
    public void SaveGitHubRepos(List<string> repos) { _ui.GitHubRepos = repos.Count > 0 ? repos : null; SaveUi(); }
    public void ShowInstalled(string id) { SelectAnywhere(id); ShowDockTab(DockTab.Details); Activate(); }
    void IOnlineHost.OpenLink(string url) => Report(Shell.OpenLink(url));

    /// Скачать файл и поставить его. Nexus без ключа или без Premium — через сайт (браузер), потом файл подхватится сам.
    public async Task<string?> InstallOnline(OnlineMod m, OnlineFile f, IProgress<(long Done, long Total)> progress, CancellationToken ct)
    {
        if (_hub == null) return "интернет-каталог недоступен";
        if (_busy) return "менеджер занят — попробуйте через пару секунд";
        string url;
        if (m.Source == "github") url = f.Url;
        else
        {
            if (!_hub.HasKey) return BrowserDownload(m, f, false);
            try { url = await _hub.NexusDownloadUrl(m.NexusId, f.NexusFileId, null, null, ct); }
            catch (OnlineException e) when (e.NeedsPremium) { return BrowserDownload(m, f, true); }
        }
        if (string.IsNullOrEmpty(url)) return "нет ссылки на файл";
        var installed = _hub.InstalledFor(m, _m.Mods);
        string saved = "";
        if (installed != null && !BackupSavesBefore("обновление " + installed.DisplayName + " с " + m.SourceName, out saved)) return "отменено";
        string path = await _hub.Download(url, f.FileName, progress, ct);
        if (f.NameUnknown) f.FileName = Path.GetFileName(path);
        return FinishOnlineInstall(m, f, path, installed, saved);
    }

    private string? BrowserDownload(OnlineMod m, OnlineFile f, bool hasKey)
    {
        bool nxm = hasKey && OnlineHub.NxmIsOurs();
        if (_onlineForm != null && !_onlineForm.IsDisposed && !_onlineForm.ExplainNexusBrowser(nxm)) return "отменено";
        string url = m.Page + "?tab=files&file_id=" + f.NexusFileId + (nxm ? "&nmm=1" : "");
        _browserWaits.RemoveAll(w => w.Mod.Key == m.Key);
        _browserWaits.Add((m, f, DateTime.Now));
        Report(Shell.OpenLink(url));
        return "browser:" + (nxm
            ? "Страница файла открыта — нажмите «Slow download» и разрешите браузеру открыть SR2 Mod Manager: мод скачается и установится сам."
            : "Страница файла открыта — нажмите «Slow download». Как только файл появится в «Загрузках», менеджер установит его сам.");
    }

    /// Поставить скачанный файл и запомнить, откуда он (для обновлений). null — получилось.
    private string? FinishOnlineInstall(OnlineMod m, OnlineFile f, string path, ModEntry? replaces, string saved = "")
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".dll" or ".zip"))
        {
            _browserWaits.RemoveAll(w => w.Mod.Key == m.Key);
            Toast(Tone.Warn, "«" + m.Name + "» — архив " + ext + ": менеджер ставит только .dll и .zip. Распакуйте его и перетащите DLL в окно.", ("Показать файл", () => Report(Shell.Reveal(path))));
            return "архив " + ext + " — распакуйте вручную (файл: " + Path.GetFileName(path) + ")";
        }
        ApplyResult r;
        _busy = true;
        try { r = _store.Install(new[] { path }); }
        finally { _busy = false; }
        string ver = (f.Version.Length > 0 ? f.Version : m.Version).TrimStart('v', 'V');
        if (r.InstalledIds.Count > 0 && _hub != null)
            _hub.SaveOrigin(r.InstalledIds, new ModOrigin
            {
                Source = m.Source, NexusId = m.NexusId, FileId = f.NexusFileId, Repo = m.Repo, Version = ver, File = f.FileName, Url = m.Page, At = DateTime.Now,
            });
        var ids = r.InstalledIds.ToList();
        string text = replaces != null
            ? replaces.DisplayName + " обновлён" + (string.IsNullOrEmpty(replaces.Version) ? "" : ": v" + replaces.Version + " → v" + ver) + " (" + m.SourceName + ")." + saved
            : "Установлен «" + m.Name + "»" + (ver.Length > 0 ? " v" + ver : "") + " с " + m.SourceName + ". Файл сохранён в ModManager\\Library.";
        var acts = replaces == null && ids.Count > 0 ? new (string, Action)[] { ("Отменить", () => UndoInstall(ids)) } : Array.Empty<(string, Action)>();
        AfterInstall(r, text, acts);
        _browserWaits.RemoveAll(w => w.Mod.Key == m.Key);
        return r.Ok ? null : string.Join("; ", r.Errors);
    }

    /// Обновление из «Обновить» в подробностях мода: найти файл новой версии, скачать, поставить.
    private async void UpdateOnline(ModEntry m, UpdateInfo u)
    {
        if (_hub == null || u.Online is not OnlineMod om || _onlineJob != null) return;
        var cts = _onlineJob = new CancellationTokenSource();
        try
        {
            string? err = await UpdateOnlineCore(m, om, u.Version, cts, "");
            if (err == null) return;
            if (err == "отменено") Toast(Tone.Neutral, "Обновление отменено.");
            else if (err.StartsWith("browser:", StringComparison.Ordinal)) Toast(Tone.Info, err.Substring(8));
            else if (err.StartsWith("several:", StringComparison.Ordinal)) { OpenOnline(null, om); Toast(Tone.Info, err.Substring(8)); }
            else Toast(Tone.Error, "Не удалось обновить " + m.DisplayName + ": " + err, ("Открыть страницу", () => Report(Shell.OpenLink(om.FilesPage))));
        }
        finally { _onlineJob = null; }
    }

    /// «Обновить все» для модов с новой версией на Nexus/GitHub: по очереди, с общим итогом.
    private async void UpdateOnlineAll(List<UpdateInfo> ups)
    {
        if (_hub == null || ups.Count == 0) return;
        if (_onlineJob != null) { Toast(Tone.Warn, "Уже идёт скачивание — дождитесь его."); return; }
        var cts = _onlineJob = new CancellationTokenSource();
        var done = new List<string>();
        var browser = new List<string>();
        var failed = new List<(string Name, string Err, OnlineMod Mod)>();
        try
        {
            int i = 0;
            foreach (var u in ups)
            {
                i++;
                var m = _m.Find(u.Id);
                if (m == null || u.Online is not OnlineMod om) continue;
                if (cts.IsCancellationRequested) break;
                string? err = await UpdateOnlineCore(m, om, u.Version, cts, ups.Count > 1 ? $" ({i} из {ups.Count})" : "", true);
                if (err == null) done.Add(m.DisplayName + " v" + u.Version);
                else if (err == "отменено") break;
                else if (err.StartsWith("browser:", StringComparison.Ordinal)) browser.Add(m.DisplayName);
                else failed.Add((m.DisplayName, err.StartsWith("several:", StringComparison.Ordinal) ? "несколько файлов — выберите нужный" : err, om));
            }
        }
        finally { _onlineJob = null; }
        var parts = new List<string>();
        if (done.Count > 0) parts.Add("Обновлено из интернета: " + string.Join(", ", done) + ".");
        if (browser.Count > 0) parts.Add("Через сайт Nexus (нажмите «Slow download» на открытых страницах, установка — сама): " + string.Join(", ", browser) + ".");
        if (failed.Count > 0) parts.Add("Не получилось: " + string.Join("; ", failed.Select(f => f.Name + " — " + f.Err)) + ".");
        if (parts.Count == 0) { Toast(Tone.Neutral, "Обновление отменено."); return; }
        var acts = failed.Count > 0 ? new (string, Action)[] { ("Открыть " + failed[0].Name, () => OpenOnline(null, failed[0].Mod)) } : Array.Empty<(string, Action)>();
        Toast(failed.Count > 0 ? Tone.Warn : Tone.Ok, string.Join(" ", parts), acts);
    }

    /// null — обновлено; "отменено", "browser:…" (скачивание через сайт), "several:…" (выбрать файл вручную) или текст ошибки.
    private async Task<string?> UpdateOnlineCore(ModEntry m, OnlineMod om, string version, CancellationTokenSource cts, string counter, bool batch = false)
    {
        if (_hub == null) return "интернет-каталог недоступен";
        Toast(Tone.Info, $"Ищу {m.DisplayName} v{version} на {om.SourceName}…{counter}", ("Отмена", () => cts.Cancel()));
        OnlineDetails d;
        try { d = await _hub.Details(om, false, cts.Token); }
        catch (OperationCanceledException) { return "отменено"; }
        catch (Exception e) { return "не открылась страница мода: " + OnlineHub.Friendly(e); }
        var mains = d.Files.Where(x => x.Installable && !x.IsOld && x.Category is "MAIN" or "LATEST").ToList();
        var f = OnlineDetail.BestFile(d);
        if (f == null) return "на " + om.SourceName + " нет файла .dll или .zip";
        if (mains.Count > 1 && !batch) return "several:У мода несколько основных файлов — выберите нужный в окне «Моды из интернета».";
        if (mains.Count > 1 && SameFile(m, mains) is { } same) f = same;
        else if (mains.Count > 1) return "several:";
        var progress = new Progress<(long Done, long Total)>(p =>
            Toast(Tone.Info, "Скачиваю " + f.Shown + ": " + (p.Total > 0 ? (int)(100.0 * p.Done / p.Total) + "%" : Theme.FileSize(p.Done)) + counter, ("Отмена", () => cts.Cancel())));
        try { return await InstallOnline(om, f, progress, cts.Token); }
        catch (OperationCanceledException) { return "отменено"; }
        catch (Exception e) { return OnlineHub.Friendly(e); }
    }

    /// Из нескольких основных файлов — тот, что установлен сейчас (по имени файла без версии).
    private OnlineFile? SameFile(ModEntry m, List<OnlineFile> files)
    {
        static string Stem(string n) => Regex.Replace(Path.GetFileNameWithoutExtension(n).ToLowerInvariant(), @"[\s._-]*v?\d+([._]\d+)*.*$", "").Trim();
        var names = new List<string> { m.FileName };
        if (_hub != null && _hub.Origins.TryGetValue(m.Id, out var o) && !string.IsNullOrEmpty(o.File)) names.Insert(0, o.File);
        foreach (var n in names)
        {
            string st = Stem(n);
            if (st.Length == 0) continue;
            var hits = files.Where(x => Stem(x.Shown) == st).ToList();
            if (hits.Count == 1) return hits[0];
        }
        return null;
    }

    /// Nexus без Premium: файл, скачанный браузером в «Загрузки», — поставить, как только он появился целиком.
    private void CheckBrowserDownloads()
    {
        if (_browserWaits.Count == 0 || _busy) return;
        string? dl = Shell.DownloadsDir();
        if (dl == null) return;
        foreach (var w in _browserWaits.ToList())
        {
            if (DateTime.Now - w.At > TimeSpan.FromHours(3)) { _browserWaits.Remove(w); continue; }
            string name = w.File.FileName;
            // имя файла известно — оно (и копии браузера « (1)»); нет — так Nexus называет файлы: «Имя-<id мода>-<версия>-<время>.zip»
            Regex rx = name.Length > 0
                ? new Regex("^" + Regex.Escape(Path.GetFileNameWithoutExtension(name)) + @"( \(\d+\))?" + Regex.Escape(Path.GetExtension(name)) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                : new Regex(@"-" + w.Mod.NexusId + @"-[\d-]+( \(\d+\))?\.(zip|dll|7z|rar)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            FileInfo? hit = null;
            try
            {
                hit = new DirectoryInfo(dl).EnumerateFiles()
                    .Where(fi => fi.LastWriteTime >= w.At.AddMinutes(-2) && rx.IsMatch(fi.Name))
                    .OrderByDescending(fi => fi.LastWriteTime).FirstOrDefault();
                if (hit == null) continue;
                using (hit.Open(FileMode.Open, FileAccess.Read, FileShare.None)) { } // браузер ещё пишет — подождать
            }
            catch { continue; }
            _browserWaits.Remove(w);
            var installed = _hub?.InstalledFor(w.Mod, _m.Mods);
            string saved = "";
            if (installed != null) BackupSavesBefore("обновление " + installed.DisplayName + " с Nexus Mods", out saved);
            if (w.File.NameUnknown) w.File.FileName = hit.Name;
            string? err = FinishOnlineInstall(w.Mod, w.File, hit.FullName, installed, saved);
            if (err == null) _onlineForm?.SetStatus(Tone.Ok, "Скачанный файл " + hit.Name + " установлен.");
        }
    }

    // ───────── ссылки nxm:// («Mod Manager Download» на сайте Nexus) ─────────

    private async void HandleNxm(string url)
    {
        if (_hub == null) return;
        var l = OnlineHub.ParseNxm(url);
        if (l == null || !l.Game.Equals(OnlineHub.NexusGame, StringComparison.OrdinalIgnoreCase))
        {
            Toast(Tone.Warn, "Эта ссылка не для Slime Rancher 2: " + url);
            return;
        }
        BringBack();
        if (!_hub.HasKey)
        {
            Toast(Tone.Warn, "Чтобы кнопка «Mod Manager Download» скачивала моды сюда, нужен API-ключ Nexus Mods (меню «Nexus» в окне загрузок).", ("Ввести ключ", () => OpenOnline()));
            return;
        }
        if (_onlineJob != null) { Toast(Tone.Warn, "Уже идёт скачивание — дождитесь его."); return; }
        var cts = _onlineJob = new CancellationTokenSource();
        try
        {
            var om = _hub.FindNexus(l.ModId) ?? new OnlineMod { Source = "nexus", NexusId = l.ModId, Name = "мод #" + l.ModId, Page = "https://www.nexusmods.com/" + OnlineHub.NexusGame + "/mods/" + l.ModId };
            OnlineFile? f = null;
            try { f = (await _hub.Details(om, false, cts.Token)).Files.FirstOrDefault(x => x.NexusFileId == l.FileId); } catch { }
            f ??= new OnlineFile { NexusFileId = l.FileId, Name = om.Name };
            Toast(Tone.Info, "Nexus Mods: получаю ссылку на " + (f.FileName.Length > 0 ? f.FileName : om.Name) + "…");
            string dl = await _hub.NexusDownloadUrl(l.ModId, l.FileId, l.Key, l.Expires, cts.Token);
            if (f.FileName.Length == 0) f.FileName = Uri.UnescapeDataString(Path.GetFileName(new Uri(dl).LocalPath));
            var installed = _hub.InstalledFor(om, _m.Mods);
            string saved = "";
            if (installed != null && !BackupSavesBefore("обновление " + installed.DisplayName + " с Nexus Mods", out saved)) return;
            var progress = new Progress<(long Done, long Total)>(p =>
            {
                string t = "Скачиваю " + f.FileName + ": " + (p.Total > 0 ? (int)(100.0 * p.Done / p.Total) + "%" : Theme.FileSize(p.Done));
                Toast(Tone.Info, t, ("Отмена", () => cts.Cancel()));
                _onlineForm?.SetStatus(Tone.Info, t, ("Отмена", () => cts.Cancel()));
            });
            string path = await _hub.Download(dl, f.FileName, progress, cts.Token);
            string? err = FinishOnlineInstall(om, f, path, installed, saved);
            if (err == null) _onlineForm?.SetStatus(Tone.Ok, "Установлен " + om.Name + " (кнопка с сайта Nexus).");
        }
        catch (OperationCanceledException) { Toast(Tone.Neutral, "Скачивание отменено."); }
        catch (Exception e) { Toast(Tone.Error, "Nexus Mods: " + OnlineHub.Friendly(e)); }
        finally { _onlineJob = null; }
    }

    /// Второй запуск лаунчера оставил команды: показать окно, ссылки nxm, файлы для установки.
    private void ProcessInbox()
    {
        if (IsDisposed) return;
        string path = InboxPath(_store);
        string[] lines;
        try
        {
            if (!File.Exists(path)) { BringBack(); return; }
            lines = File.ReadAllLines(path);
            File.Delete(path);
        }
        catch { BringBack(); return; }
        BringBack();
        var files = new List<string>();
        foreach (var line in lines)
        {
            int tab = line.IndexOf('\t');
            string cmd = tab > 0 ? line.Substring(0, tab) : line, arg = tab > 0 ? line.Substring(tab + 1) : "";
            if (cmd == "nxm") HandleNxm(arg);
            else if (cmd == "install" && File.Exists(arg)) files.Add(arg);
        }
        if (files.Count > 0) InstallFiles(files);
    }

    /// Окно — на передний план (из трея, свёрнутого состояния, из-под других окон).
    private void BringBack()
    {
        if (IsDisposed) return;
        if (!Visible)
        {   // из трея — мягко проявиться, а не «выпрыгнуть»
            if (Anim.Enabled) Opacity = 0;
            Show();
            Anim.FadeIn(this, 200);
        }
        if (_tray != null && _hiddenForGame) _tray.Visible = false;
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        bool top = TopMost;
        TopMost = true; TopMost = top;
        Activate();
    }

    // ───────── «Играть» → окно в трей, после игры — обратно ─────────

    private void HideForGame()
    {
        _hiddenForGame = true;
        _gameSeenAfterLaunch = ModStore.IsGameRunning();
        if (_gameSeenAfterLaunch) _gameSeenAt = DateTime.Now;
        _hiddenAt = DateTime.Now;
        SavePlacement();
        EnsureTray();
        _tray!.Text = "SR2 Mod Manager — вернётся после игры";
        _tray.Visible = true;
        _onlineForm?.Close();
        Hide();
    }

    private void EnsureTray()
    {
        if (_tray != null) return;
        var menu = Menus.Create(this);
        Menus.Add(menu, "Открыть менеджер", Theme.GOpen, BringBack);
        Menus.Add(menu, "Не ждать игру — закрыть менеджер", Theme.GCancel, () => { _closingAfterLaunch = true; _hiddenForGame = false; Close(); });
        _tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, ContextMenuStrip = menu, Text = "SR2 Mod Manager" };
        _tray.DoubleClick += (_, _) => BringBack();
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) BringBack(); };
    }

    /// Вызывается из Tick: ждём, пока игра запустится, а потом — пока закроется.
    private void WatchGame()
    {
        bool run = ModStore.IsGameRunning();
        if (!_gameSeenAfterLaunch)
        {
            if (run)
            {
                _gameSeenAfterLaunch = true;
                _gameSeenAt = DateTime.Now;
                if (_tray != null) _tray.Text = "SR2 Mod Manager — игра запущена, жду её закрытия";
            }
            else if (DateTime.Now - _hiddenAt > TimeSpan.FromMinutes(3)) ReturnFromGame(false);
            return;
        }
        if (run) return;
        // «Перезапустить» из игры: игру снова запустит второй лаунчер (--after-exit) — подождать её
        if (OtherLauncherRunning()) { _gameSeenAfterLaunch = false; _hiddenAt = DateTime.Now; return; }
        ReturnFromGame(true);
    }

    private static bool OtherLauncherRunning()
    {
        try
        {
            int me = Environment.ProcessId;
            foreach (var p in Process.GetProcessesByName("SR2ModLauncher")) using (p) if (p.Id != me) return true;
        }
        catch { }
        return false;
    }

    private void ReturnFromGame(bool played)
    {
        _hiddenForGame = false;
        var session = played ? DateTime.Now - _gameSeenAt : TimeSpan.Zero;
        if (_tray != null) _tray.Visible = false;
        _ui.LogFile = null;
        BringBack();
        _m.GameRunning = ModStore.IsGameRunning();
        _m.GameStarted = null;
        string? plugin = null;
        if (!_m.GameRunning && _store.TryApplyStagedPluginUpdate(out var pm)) plugin = pm;
        Reload(true);
        StartCatalogScan();
        if (!played)
        {
            Toast(Tone.Warn, "Игра не запустилась за 3 минуты — менеджер вернулся. Если Steam ещё запускает её, просто подождите.", ("Журнал", () => ShowDockTab(DockTab.Logs, true)));
            return;
        }
        var bad = _m.Mods.Select(x => (Mod: x, Stats: _m.LogFor(x))).Where(x => x.Stats != null && x.Stats.Errors > 0).OrderByDescending(x => x.Stats!.Errors).ToList();
        int total = _m.Log?.TotalErrors ?? 0;
        bool crash = session < TimeSpan.FromSeconds(45);
        string text = crash ? "Игра закрылась через " + (int)session.TotalSeconds + " с — похоже на вылет." : "Игра закрыта после " + Theme.Ago(session) + ".";
        if (bad.Count > 0)
            text += " Ошибки в журнале: " + string.Join(", ", bad.Take(3).Select(x => x.Mod.DisplayName + " — " + x.Stats!.Errors)) + (bad.Count > 3 ? " и ещё " + (bad.Count - 3) : "") + ".";
        else if (total > 0) text += " В журнале " + Theme.Count(total, "ошибка", "ошибки", "ошибок") + ".";
        else text += " Ошибок в журнале нет.";
        if (plugin != null) text += " " + plugin;
        var acts = new List<(string, Action)>();
        if (bad.Count > 0) { string id = bad[0].Mod.Id; acts.Add(("Журнал " + bad[0].Mod.DisplayName, ForMod(id, ShowLogFor))); }
        if (total > 0 || crash) acts.Add(("Весь журнал", () => ShowDockTab(DockTab.Logs, true)));
        Toast(bad.Count > 0 || total > 0 || crash ? Tone.Warn : Tone.Ok, text, acts.ToArray());
    }

    // ───────── обновление самого менеджера ─────────

    private async Task CheckSelfUpdate(bool manual)
    {
        if (_hub == null) return;
        try
        {
            var u = await _hub.CheckSelf(manual);
            if (IsDisposed) return;
            _selfUpdate = u;
            if (u != null && !manual && _ui.SkipVersion == u.Version) _selfUpdate = null;
            if (manual)
            {
                if (u == null) Toast(Tone.Ok, "У вас последняя версия менеджера — v" + AppVersion + ".");
                else _selfUpdateHidden = false;
            }
            UpdateBanner();
            SyncShellChrome();
        }
        catch (Exception e) { if (manual) Toast(Tone.Error, "Не удалось проверить обновления: " + OnlineHub.Friendly(e)); }
    }

    /// Баннер «вышла новая версия» (UpdateBanner): текст и кнопки.
    private bool TrySelfUpdateBanner(out string msg, out List<(string, Action)> acts)
    {
        msg = ""; acts = new();
        if (_selfUpdate == null || _selfUpdateHidden && !_selfUpdating) return false;
        var u = _selfUpdate;
        if (_selfUpdating) { msg = "Обновляю менеджер до v" + u.Version + "… " + _selfUpdateProgress; return true; }
        msg = "Вышла новая версия менеджера — v" + u.Version + " (у вас v" + AppVersion + ")." + (u.Date != default ? " Релиз от " + u.Date.ToString("dd.MM.yyyy") + "." : "");
        acts.Add(("Обновить", () => _ = ApplySelfUpdate()));
        acts.Add(("Что нового", ShowSelfNotes));
        acts.Add(("Позже", () => { _selfUpdateHidden = true; UpdateBanner(); RefreshUi(); }));
        return true;
    }

    private void ShowSelfNotes()
    {
        var u = _selfUpdate;
        if (u == null) return;
        string notes = u.Notes.Length > 0 ? (u.Notes.Length > 1500 ? u.Notes.Substring(0, 1500) + "…" : u.Notes) : "Описания изменений нет.";
        int a = Dialogs.Ask(this, "SR2 Mod Manager v" + u.Version, notes, new[] { "Обновить", "На GitHub", "Пропустить эту версию", "Закрыть" }, 0, Tone.Info, 3);
        if (a == 0) _ = ApplySelfUpdate();
        else if (a == 1) Report(Shell.OpenLink(u.Page));
        else if (a == 2) { _ui.SkipVersion = u.Version; SaveUi(); _selfUpdate = null; UpdateBanner(); RefreshUi(); }
    }

    private async Task ApplySelfUpdate()
    {
        var u = _selfUpdate;
        if (u == null || _hub == null || _selfUpdating) return;
        if (ModStore.IsGameRunning()) { Dialogs.Info(this, "Сначала закройте игру", "Пока Slime Rancher 2 запущен, плагин менеджера занят. Закройте игру — и нажмите «Обновить» ещё раз.", Tone.Warn); return; }
        bool lite = !OnlineHub.IsSelfContained && u.ExeUrl != null;
        long size = lite ? u.ExeSize : u.SetupSize;
        if (Dirty())
        {
            int a = Dialogs.Ask(this, "Применить отметки перед обновлением?", "Есть неприменённые изменения: " + DiffText(Diff()) + ". После обновления менеджер перезапустится.",
                new[] { "Применить", "Не сохранять", "Отмена" }, 0, Tone.Warn, 2);
            if (a == 2 || a < 0) return;
            if (a == 0) { Commit(false); if (Dirty()) return; }
        }
        _selfUpdating = true;
        _selfUpdateProgress = "";
        UpdateBanner(); RefreshUi();
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            _selfUpdateProgress = p.Total > 0 ? (int)(100.0 * p.Done / p.Total) + "% из " + Theme.FileSize(p.Total) : Theme.FileSize(p.Done);
            UpdateBanner();
        });
        try
        {
            await _hub.ApplySelf(u, progress, CancellationToken.None);
            _closingAfterLaunch = true;
            SavePlacement();
            Close();
        }
        catch (Exception e)
        {
            _selfUpdating = false;
            UpdateBanner(); RefreshUi();
            Dialogs.Info(this, "Обновление не получилось", OnlineHub.Friendly(e) + "\n\nМожно скачать установщик со страницы релиза вручную." + (size > 0 ? "" : ""), Tone.Error);
        }
    }

    // ───────── журнал: выбор мода, прошлые запуски, копирование ─────────

    private string ActiveLogPath
    {
        get
        {
            if (string.IsNullOrEmpty(_ui.LogFile)) return _store.MelonLogPath;
            string p = Path.Combine(MelonLogsDir, Path.GetFileName(_ui.LogFile));
            return File.Exists(p) ? p : _store.MelonLogPath;
        }
    }

    private bool ViewingOldLog => !string.IsNullOrEmpty(_ui.LogFile) && ActiveLogPath != _store.MelonLogPath;

    /// Меню «Мод ▾» во вкладке «Журнал»: моды, которые есть в журнале, — с числом ошибок и строк.
    private void LogModMenu()
    {
        _menu?.Dispose();
        var menu = _menu = Menus.Create(this);
        var counts = new Dictionary<string, (int Lines, int Err, int Warn)>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _m.Mods)
        {
            int lines = 0, err = 0, warn = 0;
            foreach (var l in _logLines)
            {
                if (l.Continuation || !MelonLogTail.Mentions(l, m)) continue;
                lines++;
                if (l.Level == LogLevel.Error) err++; else if (l.Level == LogLevel.Warning) warn++;
            }
            if (lines > 0) counts[m.Id] = (lines, err, warn);
        }
        Menus.Add(menu, "Все строки журнала", _ui.LogSelectedOnly ? "" : Theme.GCheck, () => { _ui.LogSelectedOnly = false; SaveUi(); SyncDockTools(); RefreshDockPage(DockTab.Logs, true); });
        if (counts.Count > 0) Menus.Separator(menu);
        var sel = _list.Selected;
        foreach (var kv in counts.OrderByDescending(k => k.Value.Err).ThenByDescending(k => k.Value.Warn).ThenBy(k => _m.NameOf(k.Key)))
        {
            var (lines, err, warn) = kv.Value;
            string id = kv.Key;
            string tail = (err > 0 ? Theme.Count(err, "ошибка", "ошибки", "ошибок") + " · " : "") + (warn > 0 ? Theme.Count(warn, "предупр.", "предупр.", "предупр.") + " · " : "") + Theme.Count(lines, "строка", "строки", "строк");
            bool on = _ui.LogSelectedOnly && sel != null && sel.Id.Equals(id, StringComparison.OrdinalIgnoreCase);
            Menus.Add(menu, _m.NameOf(id) + "   —   " + tail, on ? Theme.GCheck : err > 0 ? Theme.GError : warn > 0 ? Theme.GWarning : "", ForMod(id, ShowLogFor), true,
                err > 0 ? Theme.CoralText : (Color?)null);
        }
        if (counts.Count == 0) Menus.Add(menu, "Моды в этом журнале не упоминаются", "", () => { }, false);
        menu.Show(Cursor.Position);
    }

    /// Меню «Запуск ▾»: Latest.log или один из прошлых журналов MelonLoader\Logs.
    private void LogRunMenu()
    {
        _menu?.Dispose();
        var menu = _menu = Menus.Create(this);
        bool latest = !ViewingOldLog;
        string lt = File.Exists(_store.MelonLogPath) ? File.GetLastWriteTime(_store.MelonLogPath).ToString("dd.MM HH:mm") : "нет";
        Menus.Add(menu, "Последний запуск (Latest.log, " + lt + ")", latest ? Theme.GCheck : Theme.GDoc, () => PickLogFile(null));
        try
        {
            if (Directory.Exists(MelonLogsDir))
            {
                var logs = new DirectoryInfo(MelonLogsDir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTime).Take(15).ToList();
                if (logs.Count > 0) Menus.Separator(menu);
                foreach (var f in logs)
                {
                    string name = f.Name;
                    bool on = !latest && string.Equals(_ui.LogFile, name, StringComparison.OrdinalIgnoreCase);
                    Menus.Add(menu, f.LastWriteTime.ToString("dd.MM.yyyy HH:mm") + "   ·   " + Theme.FileSize(f.Length), on ? Theme.GCheck : Theme.GHistory, () => PickLogFile(name));
                }
            }
        }
        catch { }
        Menus.Separator(menu);
        Menus.Add(menu, "Открыть файл журнала", Theme.GOpen, () => Report(Shell.Open(ActiveLogPath)), File.Exists(ActiveLogPath));
        Menus.Add(menu, "Папка журналов MelonLoader\\Logs", Theme.GFolder, () => Report(Shell.OpenFolder(MelonLogsDir)), Directory.Exists(MelonLogsDir));
        menu.Show(Cursor.Position);
    }

    private void PickLogFile(string? name)
    {
        _ui.LogFile = name;
        SaveUi();
        LoadLogTail(true);
        SyncDockTools();
        RefreshDockPage(DockTab.Logs, true);
        if (name != null) Toast(Tone.Info, "Журнал прошлого запуска: " + name + ".", ("Вернуть последний", () => PickLogFile(null)));
    }

    /// Скопировать то, что сейчас видно во вкладке (с учётом фильтров), — чтобы отправить автору мода.
    private void CopyLogRows()
    {
        var rows = BuildLogRows();
        var text = string.Join(Environment.NewLine, rows.Select(r => r.Copy).Where(c => !string.IsNullOrEmpty(c)));
        if (text.Length == 0) { Toast(Tone.Warn, "Копировать нечего — строк нет."); return; }
        try { Clipboard.SetText(text); Toast(Tone.Ok, "Скопировано " + Theme.Count(rows.Count, "строка", "строки", "строк") + " журнала — можно вставить в сообщение автору мода."); }
        catch (Exception e) { Toast(Tone.Error, "Не удалось скопировать: " + e.Message); }
    }
}
