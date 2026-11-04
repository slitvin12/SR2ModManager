// SR2 Mod Launcher — мини-лаунчер перед запуском Slime Rancher 2.
// Без аргументов — окно выбора модов.
// Аргументы:
//   --game "<папка игры>"     явно указать папку игры
//   --profile "<имя>"         применить профиль (можно вместе с --launch, без окна)
//   --launch                  сразу запустить игру (после --profile / pending)
//   --after-exit <pid>        дождаться выхода игры (кнопка «Перезапустить» в игре), применить pending и запустить
//   --install <файлы…>        установить .dll/.zip и открыть окно (так же работают файлы, брошенные на exe)
//   --nxm <ссылка>            ссылка nxm:// с сайта Nexus Mods («Mod Manager Download»): скачать и установить мод
//   --updated <версия>        (сам себе) менеджер только что обновился с этой версии
// Окно менеджера одно на папку игры: второй запуск передаёт файлы/ссылки первому и показывает его окно.
//   --render <png>            (для проверки) нарисовать окно в PNG без побочных эффектов:
//                             [--assume-running|--assume-closed] [--width N --height N] [--select id] [--search text] [--toast text] [--drop]
//                             [--filter 0-6: все, установленные, требуют обновления, отключенные, проблемы, включённые, каталог]
//                             [--toggle id[,id…]: переключить отметки модов в памяти — как будто их отметили, но не применили]
//                             [--catalog <папка>: её моды показываются как найденные в «Загрузках»]
//                             [--design compact|fluent|slime] [--dock problems|hooks|logs|changes|details] [--dock-collapsed]
//                             [--sort колонка[:asc|:desc]: name, version, author, compat, hooks, update, size] [--picker]
//                             [--switch-design compact|fluent|slime: после показа сменить стиль на лету]
//                             [--online: окно «Моды из интернета» — --search, --select id|название, --wait сек]
//                             [--web: в «Деталях» — данные Nexus/GitHub из кэша]
//   --bench <json>            (для проверки) замеры: запуск, прокрутка, колесо, переключение мода — окно за экраном,
//                             на диске ничего не меняется: [--synthetic N: ещё N копий модов в памяти] [--frames N]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using SR2ModManager.Core;

namespace SR2ModManager.Launcher;

internal static class Program
{
    private static bool _headless;
    /// Менеджер только что обновился (аргумент --updated): с какой версии.
    public static string? UpdatedFrom;
    /// Ссылка nxm:// из командной строки — её разберёт окно после показа.
    public static string? StartupNxm;
    private static readonly string[] Flags = { "--nxm", "--updated", "--game", "--profile", "--after-exit", "--render", "--width", "--height", "--select", "--filter", "--search", "--toast", "--catalog", "--bench", "--synthetic", "--frames", "--design", "--dock", "--sort", "--switch-design", "--toggle" };

    [STAThread]
    private static int Main(string[] args)
    {
        Bench.MainStart = Stopwatch.GetTimestamp();
        if (args.Contains("--bench"))
            try { using var self = Process.GetCurrentProcess(); Bench.ProcToMainMs = (DateTime.Now - self.StartTime).TotalMilliseconds; } catch { }
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) => ReportCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ReportCrash(e.ExceptionObject as Exception);

        string? gameHint = Arg(args, "--game");
        string? profile = Arg(args, "--profile");
        string? afterExit = Arg(args, "--after-exit");
        string? render = Arg(args, "--render");
        bool launch = args.Contains("--launch");

        string? game = ModStore.FindGameDir(gameHint);
        if (game == null)
        {
            if (render != null || args.Contains("--bench")) return 2;
            using var dlg = new FolderBrowserDialog { Description = "Укажите папку Slime Rancher 2 (там, где SlimeRancher2.exe и Mods)" };
            if (dlg.ShowDialog() != DialogResult.OK || ModStore.FindGameDir(dlg.SelectedPath) == null)
            {
                MessageBox.Show("Папка игры не найдена.", "SR2 Mod Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }
            game = dlg.SelectedPath;
        }
        var store = new ModStore(game);

        if (render != null) { _headless = true; return Render(store, render, args); }
        string? bench = Arg(args, "--bench");
        if (bench != null) { _headless = true; return Bench.Run(store, bench, args); }

        store.EnsureConfig();

        if (afterExit != null)
            return RestartFlow(store, afterExit);

        if (profile != null)
        {
            if (ModStore.IsGameRunning())
            {
                MessageBox.Show("Slime Rancher 2 уже запущен. Закройте игру, чтобы сменить моды.", "SR2 Mod Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 3;
            }
            store.TryApplyStagedPluginUpdate(out _);
            var cfg = store.LoadConfig();
            var p = cfg.Profiles.FirstOrDefault(x => string.Equals(x.Name, profile, StringComparison.OrdinalIgnoreCase));
            if (p == null)
            {
                MessageBox.Show($"Профиль «{profile}» не найден.", "SR2 Mod Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 4;
            }
            var mods = store.Scan();
            var sel = ModStore.SelectionForProfile(mods, p);
            ModStore.AddMissingDependencies(mods, sel);
            store.ClearPending();
            var r = store.Apply(sel);
            if (!r.Ok) { MessageBox.Show(r.ToString(), "SR2 Mod Manager", MessageBoxButtons.OK, MessageBoxIcon.Error); return 5; }
            cfg.LastProfile = p.Name; store.SaveConfig(cfg);
            if (launch) store.LaunchGame(cfg.LaunchVia);
            return 0;
        }

        // файлы для установки: после --install или просто пути к .dll/.zip (брошенные на exe)
        var install = new List<string>();
        int ii = Array.FindIndex(args, a => a.Equals("--install", StringComparison.OrdinalIgnoreCase));
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--")) { if (Flags.Contains(a.ToLowerInvariant())) i++; continue; }
            if ((ii >= 0 && i > ii) || a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || a.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                if (File.Exists(a)) install.Add(Path.GetFullPath(a));
        }

        string? nxm = Arg(args, "--nxm") ?? args.FirstOrDefault(a => a.StartsWith("nxm://", StringComparison.OrdinalIgnoreCase));
        UpdatedFrom = Arg(args, "--updated");

        // одно окно на папку игры: если менеджер уже открыт (или ждёт в трее, пока идёт игра) — отдать ему команды
        string name = InstanceName(store.GameDir);
        Mutex? single = null;
        bool owned = false;
        try
        {
            single = new Mutex(true, name, out owned);
            if (!owned && UpdatedFrom != null)
            {
                // перезапуск после обновления: старая копия вот-вот закроется
                try { owned = single.WaitOne(20_000); } catch (AbandonedMutexException) { owned = true; }
            }
            if (!owned && UpdatedFrom == null)
            {
                ForwardToRunning(store, name, nxm, install);
                return 0;
            }
        }
        catch { /* без защиты от второго окна — не страшно */ }

        CleanupOldExe();
        EventWaitHandle? show = null;
        try { show = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show"); MainForm.ShowSignal = show; } catch { }
        StartupNxm = nxm;

        string? updated = null;
        if (store.TryApplyStagedPluginUpdate(out var msg)) updated = msg;

        try { Application.Run(new MainForm(store, install.ToArray(), updated)); }
        finally
        {
            MainForm.ShowSignal = null;
            show?.Dispose();
            if (owned) try { single?.ReleaseMutex(); } catch { }
            single?.Dispose();
        }
        return 0;
    }

    private static string InstanceName(string gameDir)
    {
        string key = Path.GetFullPath(gameDir).TrimEnd('\\', '/').ToLowerInvariant();
        uint h = 2166136261;
        foreach (char c in key) { h ^= c; h *= 16777619; }
        return @"Local\SR2ModManager-" + h.ToString("x8");
    }

    /// Второй запуск: записать команды в «входящие» и разбудить первое окно.
    private static void ForwardToRunning(ModStore store, string name, string? nxm, List<string> install)
    {
        var lines = new List<string>();
        if (nxm != null) lines.Add("nxm\t" + nxm);
        lines.AddRange(install.Select(f => "install\t" + f));
        if (lines.Count > 0)
            for (int i = 0; i < 10; i++)
                try
                {
                    Directory.CreateDirectory(store.ConfigDir);
                    File.AppendAllLines(MainForm.InboxPath(store), lines);
                    break;
                }
                catch (IOException) { Thread.Sleep(100); }
                catch { break; }
        for (int i = 0; i < 30; i++)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(name + "-show");
                ev.Set();
                try { AllowSetForegroundWindow(-1); } catch { } // первое окно сможет выйти на передний план
                return;
            }
            catch (WaitHandleCannotBeOpenedException) { Thread.Sleep(200); } // первое окно ещё запускается
            catch { return; }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// После обновления: старый exe, переименованный в .old, удалить (он мог ещё закрываться).
    private static void CleanupOldExe()
    {
        string? exe = Environment.ProcessPath;
        if (exe == null) return;
        string old = exe + ".old";
        if (!File.Exists(old)) return;
        try { File.Delete(old); return; } catch { }
        var t = new Thread(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                Thread.Sleep(1000);
                try { File.Delete(old); return; } catch { }
            }
        }) { IsBackground = true };
        t.Start();
    }

    /// Отрисовка окна в PNG (для проверки внешнего вида). Ничего не меняет на диске.
    private static int Render(ModStore store, string png, string[] args)
    {
        if (args.Contains("--online")) return RenderOnline(store, png, args);
        try
        {
            var opt = new RenderOptions
            {
                AssumeRunning = args.Contains("--assume-running") ? true : args.Contains("--assume-closed") ? false : null,
                Select = Arg(args, "--select"),
                Search = Arg(args, "--search"),
                Toast = Arg(args, "--toast"),
                Drop = args.Contains("--drop"),
                CatalogDir = Arg(args, "--catalog"),
                Design = UiPrefs.ParseDesign(Arg(args, "--design")),
                Dock = UiPrefs.ParseDock(Arg(args, "--dock")),
                DockCollapsed = args.Contains("--dock-collapsed"),
                Sort = Arg(args, "--sort"),
                Picker = args.Contains("--picker"),
                SwitchTo = UiPrefs.ParseDesign(Arg(args, "--switch-design")),
                Toggle = Arg(args, "--toggle"),
            };
            if (int.TryParse(Arg(args, "--filter"), out int f)) opt.Filter = f;
            if (args.Contains("--web")) OnlineHub.Instance = new OnlineHub(store); // каталог Nexus/GitHub из кэша — для «Деталей»
            using var form = new MainForm(store, null, null, opt);
            float s = form.DeviceDpi / 96f;
            int w = int.TryParse(Arg(args, "--width"), out int ww) ? ww : (int)(1140 * s);
            int h = int.TryParse(Arg(args, "--height"), out int hh) ? hh : (int)(780 * s);
            form.StartPosition = FormStartPosition.Manual;
            form.ShowInTaskbar = false;
            form.Location = new Point(-20000, -20000);
            form.Size = new Size(w, h);
            form.Show();
            Application.DoEvents();
            if (opt.SwitchTo != null) { form.SwitchDesignForRender(); Application.DoEvents(); }
            form.RenderTo(png);
            form.Hide();
            return 0;
        }
        catch (Exception e)
        {
            try { File.WriteAllText(png + ".error.txt", e.ToString()); } catch { }
            return 1;
        }
    }

    /// Снимок окна «Моды из интернета» (--render <png> --online [--search текст] [--select id|название] [--wait сек]).
    /// Списки и картинки — из кэша или сети; моды не ставятся.
    private static int RenderOnline(ModStore store, string png, string[] args)
    {
        Anim.Enabled = false; // снимок — сразу конечные кадры анимаций
        try
        {
            var mods = store.Scan();
            var hub = OnlineHub.Instance = new OnlineHub(store);
            using var form = new OnlineForm(hub, new RenderHost(mods));
            float s = form.DeviceDpi / 96f;
            form.StartPosition = FormStartPosition.Manual;
            form.ShowInTaskbar = false;
            form.Location = new Point(-20000, -20000);
            form.Size = new Size(int.TryParse(Arg(args, "--width"), out int ww) ? ww : (int)(1100 * s), int.TryParse(Arg(args, "--height"), out int hh) ? hh : (int)(760 * s));
            form.Show();
            var t = hub.Refresh(false);
            var limit = DateTime.Now.AddSeconds(40);
            while (!t.IsCompleted && DateTime.Now < limit) { Application.DoEvents(); Thread.Sleep(20); }
            var rv = hub.RefreshInstalledVersions(mods);
            while (!rv.IsCompleted && DateTime.Now < limit) { Application.DoEvents(); Thread.Sleep(20); }
            string? search = Arg(args, "--search"), sel = Arg(args, "--select");
            if (search != null) form.Find(search);
            if (sel != null)
            {
                var m = hub.All.FirstOrDefault(x => x.Key.Equals(sel, StringComparison.OrdinalIgnoreCase) || x.NexusId.ToString() == sel
                    || x.Name.Equals(sel, StringComparison.OrdinalIgnoreCase) || x.Repo.Equals(sel, StringComparison.OrdinalIgnoreCase));
                if (m != null) form.ShowMod(m);
            }
            var until = DateTime.Now.AddSeconds(double.TryParse(Arg(args, "--wait"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w) ? w : 6);
            // окно за экраном не получает WM_PAINT: картинки начинают грузиться при отрисовке — рисуем черновики
            using (var scratch = new Bitmap(form.Width, form.Height))
                while (DateTime.Now < until)
                {
                    form.DrawToBitmap(scratch, new Rectangle(0, 0, form.Width, form.Height));
                    for (int i = 0; i < 25; i++) { Application.DoEvents(); Thread.Sleep(25); }
                }
            using var bmp = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(png)) ?? ".");
            bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            form.Hide();
            return 0;
        }
        catch (Exception e)
        {
            try { File.WriteAllText(png + ".error.txt", e.ToString()); } catch { }
            return 1;
        }
    }

    private sealed class RenderHost : IOnlineHost
    {
        private readonly List<ModEntry> _mods;
        public RenderHost(List<ModEntry> mods) { _mods = mods; }
        public IReadOnlyList<ModEntry> InstalledMods => _mods;
        public System.Threading.Tasks.Task<string?> InstallOnline(OnlineMod m, OnlineFile f, IProgress<(long Done, long Total)> progress, CancellationToken ct)
            => System.Threading.Tasks.Task.FromResult<string?>("снимок окна — без установки");
        public void ShowInstalled(string id) { }
        public void OpenLink(string url) { }
        public List<string> GitHubRepos => new();
        public void SaveGitHubRepos(List<string> repos) { }
    }

    /// «Перезапустить игру» из плагина: ждём закрытия, применяем pending, запускаем снова.
    private static int RestartFlow(ModStore store, string pidText)
    {
        try
        {
            if (int.TryParse(pidText, out int pid))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.WaitForExit(120_000);
                }
                catch (ArgumentException) { /* уже закрыта */ }
            }
            // Подождать, пока Steam увидит, что игра закрыта, и освободятся файлы.
            for (int i = 0; i < 60 && ModStore.IsGameRunning(); i++) Thread.Sleep(1000);
            Thread.Sleep(3000);
            store.TryApplyStagedPluginUpdate(out _);
            var r = store.ApplyPending();
            if (r != null && !r.Ok)
                MessageBox.Show("Не все изменения удалось применить (их применит менеджер при следующем запуске):\n\n" + r,
                    "SR2 Mod Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            store.LaunchGame(store.LoadConfig().LaunchVia);
            return 0;
        }
        catch (Exception e)
        {
            MessageBox.Show("Перезапуск не удался: " + e.Message, "SR2 Mod Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void ReportCrash(Exception? e)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SR2ModLauncher-error.txt");
        try { System.IO.File.AppendAllText(path, DateTime.Now + " " + e + Environment.NewLine); } catch { }
        if (_headless) { Environment.Exit(9); return; }
        MessageBox.Show("Ошибка лаунчера: " + e?.Message + "\n\nПодробности: " + path, "SR2 Mod Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private static string? Arg(string[] a, string name)
    {
        int i = Array.FindIndex(a, x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }
}


