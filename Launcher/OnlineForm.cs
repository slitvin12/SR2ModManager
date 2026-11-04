// OnlineForm.cs — окно «Моды из интернета»: список модов Slime Rancher 2 с Nexus Mods и GitHub (поиск, источник,
// сортировка), справа — картинки, описание, файлы и ссылки выбранного мода. «Установить» скачивает файл в
// ModManager\Library и ставит его в Mods (это делает главное окно — IOnlineHost), отметки «установлен» и
// «обновление» — по установленным модам.
#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SR2ModManager.Core;

namespace SR2ModManager.Launcher;

internal interface IOnlineHost
{
    IReadOnlyList<ModEntry> InstalledMods { get; }
    /// Скачать и поставить файл мода; null — готово (итог главное окно покажет само), иначе текст ошибки.
    Task<string?> InstallOnline(OnlineMod m, OnlineFile f, IProgress<(long Done, long Total)> progress, CancellationToken ct);
    void ShowInstalled(string id);
    void OpenLink(string url);
    List<string> GitHubRepos { get; }
    void SaveGitHubRepos(List<string> repos);
}

/// Холст с вертикальной прокруткой: колесо, перетаскивание ползунка, щелчок по дорожке.
internal class ScrollCanvas : Canvas
{
    protected int ScrollY, ContentH;
    private bool _dragBar;
    private int _dragFrom, _dragScroll;

    private SmoothScroll? _smooth;

    public ScrollCanvas() { BackColor = Theme.Cream; SmoothHover = true; }

    protected int MaxScroll => Math.Max(0, ContentH - Height);
    protected int BarW => Px(10);

    private SmoothScroll Smooth => _smooth ??= new SmoothScroll(this, () => ScrollY, v =>
    {
        ScrollY = v;
        Invalidate();
        Update();
        var p = PointToClient(Cursor.Position);
        if (ClientRectangle.Contains(p)) UpdateHover(p);
    }, () => MaxScroll);

    /// Сразу (перетаскивание ползунка, новое содержимое).
    public void ScrollTo(int y) { _smooth?.Stop(); int n = Math.Clamp(y, 0, MaxScroll); if (n != ScrollY) { ScrollY = n; Invalidate(); } }
    /// Плавно (колесо, щелчок по дорожке, «показать выбранное»).
    public void ScrollSmooth(int y) => Smooth.To(y);
    public void ScrollTop() => ScrollTo(0);
    /// Вернуться наверх без анимации (смена содержимого).
    protected void ResetScroll() { _smooth?.Stop(); ScrollY = 0; }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Smooth.By(-e.Delta * Px(72) / 120);
    }

    private Rectangle Thumb()
    {
        if (ContentH <= Height) return Rectangle.Empty;
        int track = Height - Px(8);
        int th = Math.Max(Px(36), track * Height / Math.Max(1, ContentH));
        int ty = Px(4) + (int)((long)(track - th) * ScrollY / Math.Max(1, MaxScroll));
        return new Rectangle(Width - BarW, ty, BarW, th);
    }

    protected void DrawBar(Graphics g)
    {
        var t = Thumb();
        if (t.IsEmpty) return;
        Theme.FillRound(g, new RectangleF(t.X + Px(3), t.Y, Px(4), t.Height), Px(2), _dragBar ? Theme.Hint : Theme.LineDark);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && ContentH > Height && e.X >= Width - BarW)
        {
            var t = Thumb();
            if (t.Contains(e.Location)) { _dragBar = true; _dragFrom = e.Y; _dragScroll = ScrollY; Capture = true; Invalidate(); return; }
            Smooth.By((e.Y < t.Y ? -1 : 1) * Height * 9 / 10);
            return;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragBar)
        {
            var t = Thumb();
            int track = Height - Px(8) - t.Height;
            ScrollTo(_dragScroll + (int)((long)(e.Y - _dragFrom) * MaxScroll / Math.Max(1, track)));
            return;
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_dragBar) { _dragBar = false; Capture = false; Invalidate(); return; }
        base.OnMouseUp(e);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); _smooth?.Stop(); ScrollY = Math.Clamp(ScrollY, 0, MaxScroll); }

    // ── общие кусочки рисования

    protected static string Num(long n) => n >= 1_000_000 ? (n / 1_000_000.0).ToString("0.#") + " млн" : n >= 10_000 ? (n / 1000.0).ToString("0") + " тыс." : n >= 1000 ? (n / 1000.0).ToString("0.#") + " тыс." : n.ToString();

    protected static string When(DateTime d)
    {
        if (d == default) return "";
        var t = DateTime.Now - d;
        if (t.TotalDays < 1) return "сегодня";
        if (t.TotalDays < 2) return "вчера";
        if (t.TotalDays < 31) return Theme.Count((int)t.TotalDays, "день", "дня", "дней") + " назад";
        if (t.TotalDays < 365) return Theme.Count((int)(t.TotalDays / 30.4), "месяц", "месяца", "месяцев") + " назад";
        return d.ToString("dd.MM.yyyy");
    }

    // Готовые уменьшенные картинки нужного размера со скруглёнными краями: пересчёт бикубиком на каждом кадре
    // (прокрутка, наведение) стоил по миллисекунде-две на картинку, а копирование готовой — доли миллисекунды.
    private static readonly Dictionary<(Image, int, int, int, bool, int), Bitmap> Scaled = new();
    private static readonly Dictionary<Image, double> FirstSeen = new();
    private const int FadeMs = 220;
    public static int ScaledBuilt;   // сколько раз картинка пересчитывалась (для замеров)

    private static Bitmap ScaledCover(Image img, int w, int h, int rad, bool contain)
    {
        var key = (img, w, h, rad, contain, contain ? Theme.Generation : 0);
        if (Scaled.TryGetValue(key, out var hit)) return hit;
        if (Scaled.Count > 160) { foreach (var b in Scaled.Values) b.Dispose(); Scaled.Clear(); }
        if (w * h > 120_000) // большая картинка новой ширины (окно тянут) — прежние большие копии не нужны
            foreach (var k in Scaled.Keys.Where(k => ReferenceEquals(k.Item1, img) && k.Item2 * k.Item3 > 120_000).ToList()) { Scaled[k].Dispose(); Scaled.Remove(k); }
        ScaledBuilt++;
        using var full = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(full))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            float k = contain ? Math.Min((float)w / img.Width, (float)h / img.Height) : Math.Max((float)w / img.Width, (float)h / img.Height);
            float iw = img.Width * k, ih = img.Height * k;
            if (contain) g.Clear(Theme.Beige);
            using var ia = new System.Drawing.Imaging.ImageAttributes();
            ia.SetWrapMode(WrapMode.TileFlipXY); // без светлой каймы по краям при уменьшении
            g.DrawImage(img, new Rectangle((int)Math.Round((w - iw) / 2f), (int)Math.Round((h - ih) / 2f), (int)Math.Round(iw), (int)Math.Round(ih)), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, ia);
        }
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        using (var tb = new TextureBrush(full))
        using (var path = Theme.RoundRect(new RectangleF(0, 0, w, h), rad))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.FillPath(tb, path);
        }
        Scaled[key] = bmp;
        return bmp;
    }

    /// Непрозрачность только что показанной картинки: проявляется за ~0,2 с, дальше — 1.
    private float FadeFor(Image img)
    {
        if (!Anim.Enabled) return 1f;
        double now = Anim.Now;
        if (!FirstSeen.TryGetValue(img, out double t0)) FirstSeen[img] = t0 = now;
        float a = (float)Math.Clamp((now - t0) / FadeMs, 0, 1);
        if (a < 1f) Anim.Watch(this, (int)(FadeMs - (now - t0)) + 20);
        return a;
    }

    /// Картинка «по размеру с обрезкой» (cover) в скруглённом прямоугольнике.
    protected void DrawCover(Graphics g, Image img, Rectangle r, float rad, bool contain = false)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        var bmp = ScaledCover(img, r.Width, r.Height, (int)Math.Round(rad), contain);
        float a = FadeFor(img);
        var im = g.InterpolationMode; var pm = g.PixelOffsetMode;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        if (a >= 1f) g.DrawImage(bmp, r, 0, 0, r.Width, r.Height, GraphicsUnit.Pixel);
        else
        {
            Theme.FillRound(g, r, rad, Theme.Beige); // проявляется поверх заглушки
            using var ia = new System.Drawing.Imaging.ImageAttributes();
            ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = a });
            g.DrawImage(bmp, r, 0, 0, r.Width, r.Height, GraphicsUnit.Pixel, ia);
        }
        g.InterpolationMode = im; g.PixelOffsetMode = pm;
    }

    protected void Placeholder(Graphics g, Rectangle r, float rad, string source)
    {
        Theme.FillRound(g, r, rad, Theme.Beige);
        string t = source == "github" ? "GitHub" : "Nexus";
        Theme.Text(g, t, Theme.SmallBold, r, Theme.Hint, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    /// Кнопка-капсула, нарисованная на холсте (с наведением и подсказкой). Возвращает её прямоугольник.
    protected Rectangle Button(Graphics g, int x, int y, string text, string glyph, string key, Action? act, bool primary = false, string? tip = null, bool enabled = true, int h = 0)
    {
        if (h == 0) h = Px(32);
        int w = Theme.Measure(text, Theme.ButtonFont).Width + Px(28) + (glyph.Length > 0 ? Px(22) : 0);
        var r = new Rectangle(x, y, w, h);
        float hot = enabled ? Hot(key) : 0f;
        bool down = enabled && IsDown(key);
        Color bg = primary ? (down ? Theme.Mix(Theme.TealDark, Theme.Navy, 0.12f) : Theme.Mix(Theme.Teal, Theme.TealDark, hot)) : (down ? Theme.BeigeDark : Theme.Mix(Theme.Beige, Theme.Mix(Theme.Beige, Theme.BeigeDark, 0.5f), hot));
        Color fg = primary ? Color.White : Theme.Navy;
        if (!enabled) { bg = Theme.Mix(bg, Theme.Cream, 0.5f); fg = primary ? Color.FromArgb(230, 255, 255, 255) : Theme.Hint; }
        Theme.FillRound(g, r, h / 2f, bg);
        int tx = r.X + Px(14);
        if (glyph.Length > 0) { Theme.Glyph(g, glyph, new Rectangle(tx - Px(2), r.Y, Px(18), h), fg, Theme.IconsSmall); tx += Px(22); }
        Theme.Text(g, text, Theme.ButtonFont, new Rectangle(tx, r.Y, r.Right - tx - Px(10), h), fg);
        AddHit(r, key, enabled ? act : null, tip, null, enabled);
        return r;
    }

    protected static int ButtonW(Surface s, string text, string glyph) => Theme.Measure(text, Theme.ButtonFont).Width + s.Px(28) + (glyph.Length > 0 ? s.Px(22) : 0);

    protected int SectionTitle(Graphics g, string title, int x, int y, int w)
    {
        Theme.Text(g, title, Theme.Section, new Rectangle(x, y, w, Px(18)), Theme.Hint);
        using var p = new Pen(Theme.Line, Math.Max(1f, S));
        int tw = Theme.Measure(title, Theme.Section).Width + Px(10);
        g.DrawLine(p, x + tw, y + Px(9), x + w, y + Px(9));
        return y + Px(26);
    }

    /// Чип (капсула) с текстом; возвращает правый край.
    protected int Chip(Graphics g, int x, int y, string text, Color bg, Color fg)
    {
        var r = Theme.Pill(g, x, y, Px(22), text, Theme.SmallBold, bg, fg);
        return r.Right + Px(6);
    }
}

/// Список модов: карточки с картинкой, автором, версией, загрузками и метками «установлен» / «обновление».
internal sealed class OnlineList : ScrollCanvas
{
    public List<OnlineMod> Items = new();
    public OnlineMod? Selected;
    public Func<OnlineMod, (string Text, Tone Tone)?>? Badge;
    public string Empty = "", EmptySub = "";
    public event Action<OnlineMod>? Picked;
    public event Action<OnlineMod, Point>? Context;
    private readonly OnlineHub _hub;

    public OnlineList(OnlineHub hub) { _hub = hub; }

    private int CardH => Px(88);
    private int Gap => Px(6);

    public void SetItems(List<OnlineMod> items, bool keepScroll)
    {
        Items = items;
        if (!keepScroll) ResetScroll();
        ContentH = Px(8) + Items.Count * (CardH + Gap) + Px(8);
        ScrollY = Math.Clamp(ScrollY, 0, MaxScroll);
        Invalidate();
    }

    public void Pick(OnlineMod m)
    {
        Selected = m;
        EnsureVisible(m);
        Invalidate();
        Picked?.Invoke(m);
    }

    /// Прокрутить так, чтобы карточка была видна (выбор с клавиатуры, «Открыть в менеджере», после пересборки списка).
    public void EnsureVisible(OnlineMod m)
    {
        int i = Items.IndexOf(m);
        if (i < 0) return;
        int top = Px(8) + i * (CardH + Gap);
        if (top < ScrollY) ScrollSmooth(top - Px(8));
        else if (top + CardH > ScrollY + Height) ScrollSmooth(top + CardH - Height + Px(8));
    }

    public void MoveSel(int d)
    {
        if (Items.Count == 0) return;
        int i = Selected == null ? -1 : Items.IndexOf(Selected);
        Pick(Items[Math.Clamp(i + d, 0, Items.Count - 1)]);
    }

    protected override void Draw(Graphics g)
    {
        ContentH = Px(8) + Items.Count * (CardH + Gap) + Px(8);
        if (Items.Count == 0)
        {
            Theme.Text(g, Empty, Theme.Strong, new Rectangle(Px(20), Height / 2 - Px(30), Width - Px(40), Px(26)), Theme.Navy, TextFormatFlags.HorizontalCenter);
            Theme.Wrap(g, EmptySub, Theme.Body, new Rectangle(Px(30), Height / 2, Width - Px(60), Px(80)), Theme.Hint, true);
            return;
        }
        int w = Width - Px(16) - BarW / 2;
        int first = Math.Max(0, (ScrollY - Px(8)) / (CardH + Gap));
        for (int i = first; i < Items.Count; i++)
        {
            int y = Px(8) + i * (CardH + Gap) - ScrollY;
            if (y > Height) break;
            var m = Items[i];
            var r = new Rectangle(Px(8), y, w, CardH);
            string key = "m:" + m.Key;
            bool sel = Selected != null && Selected.Key == m.Key;
            float hot = Hot(key);
            Theme.FillRound(g, r, Px(8), sel ? Theme.Selected : Theme.Mix(Theme.Paper, Theme.RowHover, hot));
            Theme.StrokeRound(g, r, Px(8), sel ? Theme.Teal : Theme.Mix(Theme.Line, Theme.LineDark, hot * 0.6f), Math.Max(1f, S) * (sel ? 1.5f : 1f));
            var tr = new Rectangle(r.X + Px(10), r.Y + Px(10), Px(120), Px(68));
            var img = _hub.TryImage(m.Thumb.Length > 0 ? m.Thumb : m.Picture, Invalidate);
            if (img != null) DrawCover(g, img, tr, Px(6)); else Placeholder(g, tr, Px(6), m.Source);
            int tx = tr.Right + Px(12), right = r.Right - Px(12);
            // метка справа
            var b = Badge?.Invoke(m);
            int nameRight = right;
            if (b is { } bb)
            {
                var (bg, fg) = bb.Tone switch { Tone.Info => (Theme.BlueTint, Theme.BlueText), Tone.Warn => (Theme.OrangeTint, Theme.OrangeText), _ => (Theme.TealTint, Theme.TealText) };
                var pr = Theme.Pill(g, right, r.Y + Px(9), Px(20), bb.Text, Theme.SmallBold, bg, fg, null, null, true);
                nameRight = pr.X - Px(8);
            }
            Theme.Text(g, m.Name, Theme.Strong, new Rectangle(tx, r.Y + Px(8), nameRight - tx, Px(22)), Theme.Navy, TextFormatFlags.EndEllipsis);
            var meta = new List<string> { m.SourceName };
            if (m.Author.Length > 0) meta.Add(m.Author);
            if (m.Version.Length > 0) meta.Add("v" + m.Version.TrimStart('v', 'V'));
            if (m.Source == "nexus" && m.Downloads > 0) meta.Add("↓ " + Num(m.Downloads));
            if (m.Source == "github" && m.Stars > 0) meta.Add("★ " + Num(m.Stars));
            string upd = When(m.Updated);
            if (upd.Length > 0) meta.Add(upd);
            Theme.Text(g, string.Join("  ·  ", meta), Theme.Small, new Rectangle(tx, r.Y + Px(31), right - tx, Px(18)), Theme.Hint, TextFormatFlags.EndEllipsis);
            string sum = m.Summary.Length > 0 ? m.Summary : "Описания нет";
            Theme.Wrap(g, sum, Theme.Small, new Rectangle(tx, r.Y + Px(51), right - tx, Theme.LineHeight(Theme.Small) * 2), m.Summary.Length > 0 ? Theme.NavySoft : Theme.Hint);
            var mm = m;
            AddHit(r, key, () => Pick(mm), null, p => Context?.Invoke(mm, p));
        }
        DrawBar(g);
    }
}

/// Подробности выбранного мода: картинки, кнопки, файлы, описание, что нового, ссылки.
internal sealed class OnlineDetail : ScrollCanvas
{
    private readonly OnlineHub _hub;
    public OnlineMod? Mod;
    public OnlineDetails? Info;
    public string? Error;
    public bool Loading;
    public ModEntry? Installed;
    public UpdateInfo? NewVersion;
    public int Image;
    public bool ShowOld, FullText;
    /// Что сейчас скачивается: файл и доля (−1 — неизвестно).
    public OnlineFile? Busy;
    public double BusyPart = -1;
    public string BusyText = "";

    public event Action<OnlineFile>? InstallFile;
    public event Action? InstallBest;
    public event Action<string>? Link;
    public event Action? Retry;
    public event Action? ShowInList;
    public event Action? Cancel;

    private readonly Tween _fade = new(1f);   // другой мод — содержимое мягко проявляется

    public OnlineDetail(OnlineHub hub) { _hub = hub; }

    public void Show(OnlineMod? m, bool resetScroll)
    {
        bool other = m?.Key != Mod?.Key;
        if (resetScroll || other) { ResetScroll(); Image = 0; ShowOld = false; FullText = false; }
        if (other && m != null && IsHandleCreated && Visible) { _fade.Snap(0.25f); _fade.To(1f, 220, this); }
        Mod = m;
        Invalidate();
    }

    protected override void Draw(Graphics g)
    {
        DrawContent(g);
        float f = _fade.Value;
        if (f < 1f) { using var b = new SolidBrush(Theme.Alpha(BackColor, (int)((1f - f) * 255))); g.FillRectangle(b, ClientRectangle); }
    }

    /// Лучший файл для кнопки «Установить»: основной и последний, который можно поставить.
    public static OnlineFile? BestFile(OnlineDetails? d)
    {
        if (d == null) return null;
        var ok = d.Files.Where(f => f.Installable && !f.IsOld).ToList();
        return ok.FirstOrDefault(f => f.Category is "MAIN" or "LATEST" && f.Primary) ?? ok.FirstOrDefault(f => f.Category is "MAIN" or "LATEST") ?? ok.FirstOrDefault();
    }

    private void DrawContent(Graphics g)
    {
        var m = Mod;
        if (m == null)
        {
            Theme.Text(g, "Выберите мод слева", Theme.Strong, new Rectangle(0, Height / 2 - Px(24), Width, Px(26)), Theme.Navy, TextFormatFlags.HorizontalCenter);
            Theme.Text(g, "Здесь появятся картинки, описание, файлы и ссылки", Theme.Body, new Rectangle(0, Height / 2 + Px(4), Width, Px(22)), Theme.Hint, TextFormatFlags.HorizontalCenter);
            return;
        }
        int x = Px(22), w = Width - Px(44) - BarW / 2, y = Px(16) - ScrollY;
        var d = Info;

        // ── картинки
        var imgs = new List<string>();
        if (d != null) imgs.AddRange(d.Images);
        if (imgs.Count == 0 && m.Picture.Length > 0) imgs.Add(m.Picture);
        if (imgs.Count == 0 && m.Source == "github" && m.Thumb.Length > 0) imgs.Add(m.Thumb);
        Image = Math.Clamp(Image, 0, Math.Max(0, imgs.Count - 1));
        int ih = Math.Min(Px(340), w * 9 / 16);
        if (imgs.Count > 0)
        {
            var ar = new Rectangle(x, y, w, ih);
            var img = _hub.TryImage(imgs[Image], Invalidate);
            if (img != null) DrawCover(g, img, ar, Px(10), true);
            else { Theme.FillRound(g, ar, Px(10), Theme.Beige); Theme.Text(g, "Картинка загружается…", Theme.Body, ar, Theme.Hint, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter); }
            Theme.StrokeRound(g, ar, Px(10), Theme.Line, Math.Max(1f, S));
            string url = imgs[Image];
            AddHit(ar, "img", () => Link?.Invoke(url), "Открыть картинку в браузере");
            y += ih + Px(8);
            if (imgs.Count > 1)
            {
                int tw = Px(72), th = Px(42), tx = x;
                for (int i = 0; i < imgs.Count && tx + tw <= x + w; i++)
                {
                    var r = new Rectangle(tx, y, tw, th);
                    var ti = _hub.TryImage(imgs[i], Invalidate);
                    if (ti != null) DrawCover(g, ti, r, Px(5)); else Theme.FillRound(g, r, Px(5), Theme.Beige);
                    bool on = i == Image;
                    Theme.StrokeRound(g, r, Px(5), on ? Theme.Teal : IsHover("th:" + i) ? Theme.LineDark : Theme.Line, Math.Max(1f, S) * (on ? 2f : 1f));
                    int ii = i;
                    AddHit(r, "th:" + i, () => { Image = ii; Invalidate(); }, "Картинка " + (i + 1) + " из " + imgs.Count);
                    tx += tw + Px(6);
                }
                y += th + Px(10);
            }
            y += Px(6);
        }

        // ── заголовок
        Theme.Text(g, m.Name, Theme.H2, new Rectangle(x, y, w, Px(32)), Theme.Navy, TextFormatFlags.EndEllipsis);
        y += Px(32);
        var meta = new List<string> { m.SourceName };
        if (m.Author.Length > 0) meta.Add("автор: " + m.Author);
        string ver = d?.LatestVersion.Length > 0 ? d.LatestVersion : m.Version;
        if (ver.Length > 0) meta.Add("v" + ver.TrimStart('v', 'V'));
        if (m.Downloads > 0) meta.Add(Num(m.Downloads) + " загрузок");
        if (m.Endorsements > 0) meta.Add("♥ " + Num(m.Endorsements));
        if (m.Stars > 0) meta.Add("★ " + Num(m.Stars));
        if (m.Updated != default) meta.Add("обновлён " + When(m.Updated));
        if (m.Category.Length > 0) meta.Add(m.Category);
        int mh = Theme.WrapHeight(string.Join("  ·  ", meta), Theme.Body, w);
        Theme.Wrap(g, string.Join("  ·  ", meta), Theme.Body, new Rectangle(x, y, w, mh + Px(2)), Theme.Hint);
        y += mh + Px(10);

        // ── установлен / обновление
        if (Installed != null)
        {
            string iv = string.IsNullOrEmpty(Installed.Version) ? "" : " v" + Installed.Version;
            int cx = Chip(g, x, y, "Установлен" + iv + (Installed.Enabled ? "" : " (выключен)"), Theme.TealTint, Theme.TealText);
            if (NewVersion != null) cx = Chip(g, cx, y, "Новая версия v" + NewVersion.Version, Theme.BlueTint, Theme.BlueText);
            y += Px(30);
        }

        // ── кнопки
        var best = BestFile(d);
        int bx = x;
        if (Busy != null)
        {
            var pr = new Rectangle(x, y, Math.Min(w, Px(360)), Px(32));
            Theme.FillRound(g, pr, pr.Height / 2f, Theme.Beige);
            if (BusyPart >= 0)
            {
                var fill = new Rectangle(pr.X, pr.Y, Math.Max(pr.Height, (int)(pr.Width * Math.Min(1, BusyPart))), pr.Height);
                Theme.FillRound(g, fill, pr.Height / 2f, Theme.Mix(Theme.Teal, Theme.Beige, 0.35f));
            }
            Theme.Text(g, BusyText, Theme.SmallBold, new Rectangle(pr.X + Px(14), pr.Y, pr.Width - Px(28), pr.Height), Theme.Navy, TextFormatFlags.EndEllipsis);
            bx = pr.Right + Px(8);
            Button(g, bx, y, "Отмена", Theme.GCancel, "b:cancel", () => Cancel?.Invoke());
            y += Px(42);
        }
        else
        {
            string main = Installed == null ? "Установить" : NewVersion != null ? "Обновить до v" + NewVersion.Version : "Переустановить";
            if (best != null && best.Version.Length > 0 && Installed == null) main += " v" + best.Version.TrimStart('v', 'V');
            bool can = best != null;
            string tip = best != null ? "Скачать " + best.Shown + (best.Size > 0 ? " (" + Theme.FileSize(best.Size) + ")" : "") + " и поставить в Mods"
                : Loading ? "Загружается список файлов…" : "Файла, который можно поставить (.dll или .zip), не нашлось — откройте страницу мода";
            var r1 = Button(g, bx, y, main, Theme.GDownload, "b:inst", () => InstallBest?.Invoke(), true, tip, can && !Loading);
            bx = r1.Right + Px(8);
            string open = "Открыть на " + m.SourceName;
            if (bx + ButtonW(this, open, Theme.GOpen) > x + w) { y += Px(40); bx = x; }
            var r2 = Button(g, bx, y, open, Theme.GOpen, "b:page", () => Link?.Invoke(m.Page), false, m.Page);
            bx = r2.Right + Px(8);
            if (Installed != null)
            {
                if (bx + ButtonW(this, "В списке", Theme.GPin) > x + w) { y += Px(40); bx = x; }
                Button(g, bx, y, "В списке", Theme.GPin, "b:list", () => ShowInList?.Invoke(), false, "Показать установленный мод в главном окне");
            }
            y += Px(44);
        }

        if (m.Summary.Length > 0 && (d == null || !d.Description.StartsWith(m.Summary.Substring(0, Math.Min(40, m.Summary.Length)), StringComparison.Ordinal)))
        {
            int sh = Theme.WrapHeight(m.Summary, Theme.Body, w);
            Theme.Wrap(g, m.Summary, Theme.Body, new Rectangle(x, y, w, sh + Px(2)), Theme.Navy);
            y += sh + Px(14);
        }

        // ── файлы
        y = SectionTitle(g, "ФАЙЛЫ", x, y, w);
        if (d == null)
        {
            if (Error != null)
            {
                int eh = Theme.WrapHeight("Не удалось загрузить: " + Error, Theme.Body, w);
                Theme.Wrap(g, "Не удалось загрузить: " + Error, Theme.Body, new Rectangle(x, y, w, eh + Px(2)), Theme.CoralText);
                y += eh + Px(8);
                Button(g, x, y, "Повторить", Theme.GRefresh, "b:retry", () => Retry?.Invoke());
                y += Px(44);
            }
            else { Theme.Text(g, "Загружается…", Theme.Body, new Rectangle(x, y, w, Px(22)), Theme.Hint); y += Px(30); }
        }
        else
        {
            var files = d.Files.Where(f => ShowOld || !f.IsOld).ToList();
            int old = d.Files.Count(f => f.IsOld);
            if (d.Files.Count == 0)
            {
                string none = m.Source == "github" ? "У репозитория нет релизов с файлами — мод, скорее всего, надо собирать из исходников. Загляните на страницу." : "Файлов нет — загляните на страницу мода.";
                int nh = Theme.WrapHeight(none, Theme.Body, w);
                Theme.Wrap(g, none, Theme.Body, new Rectangle(x, y, w, nh + Px(2)), Theme.Hint);
                y += nh + Px(12);
            }
            foreach (var f in files) y = FileRow(g, m, f, x, y, w);
            if (old > 0)
            {
                string t = ShowOld ? "Скрыть старые версии" : "Показать старые версии (" + old + ")";
                var r = new Rectangle(x, y, Theme.Measure(t, Theme.SmallBold).Width + Px(4), Px(22));
                Theme.Text(g, t, Theme.SmallBold, r, IsHover("old") ? Theme.TealDark : Theme.TealText);
                AddHit(r, "old", () => { ShowOld = !ShowOld; Invalidate(); });
                y += Px(30);
            }
        }
        y += Px(6);

        // ── описание
        if (d != null && d.Description.Length > 0)
        {
            y = SectionTitle(g, "ОПИСАНИЕ", x, y, w);
            y = LongText(g, d.Description, x, y, w, FullText ? int.MaxValue : 28, "full", () => { FullText = !FullText; Invalidate(); });
        }
        if (d != null && d.Notes.Length > 0)
        {
            y = SectionTitle(g, "ЧТО НОВОГО" + (d.LatestVersion.Length > 0 ? " В V" + d.LatestVersion.ToUpperInvariant() : ""), x, y, w);
            y = LongText(g, d.Notes, x, y, w, 14, null, null);
        }

        // ── ссылки
        y = SectionTitle(g, "ССЫЛКИ", x, y, w);
        var links = new List<WebLink> { new(m.SourceName + ": страница мода", m.Page), new(m.Source == "nexus" ? "Nexus Mods: файлы" : "GitHub: релизы", m.FilesPage) };
        if (m.Source == "github") { links.Add(new WebLink("GitHub: исходный код", m.Page)); links.Add(new WebLink("Автор: " + m.Author, m.AuthorPage)); }
        if (m.Source == "nexus") links.Add(new WebLink("Nexus Mods: обсуждение и ошибки", m.Page + "?tab=posts"));
        if (d != null) links.AddRange(d.Links.Where(l => !links.Any(k => k.Url == l.Url)));
        int li = 0;
        foreach (var l in links.Where(l => l.Url.Length > 0).DistinctBy(l => l.Text + l.Url))
        {
            string key = "lnk:" + li++;
            var r = new Rectangle(x, y, w, Px(24));
            bool hot = IsHover(key);
            Theme.Glyph(g, Theme.GOpen, new Rectangle(x, y, Px(16), Px(24)), hot ? Theme.TealDark : Theme.Hint, Theme.IconsSmall);
            int tw = Math.Min(Theme.Measure(l.Text, Theme.Body).Width + Px(2), w - Px(24));
            Theme.Text(g, l.Text, Theme.Body, new Rectangle(x + Px(22), y, tw, Px(24)), hot ? Theme.TealDark : Theme.TealText, TextFormatFlags.EndEllipsis);
            Theme.Text(g, l.Url, Theme.Small, new Rectangle(x + Px(30) + tw, y, w - tw - Px(30), Px(24)), Theme.Hint, TextFormatFlags.EndEllipsis);
            string url = l.Url;
            AddHit(r, key, () => Link?.Invoke(url), url);
            y += Px(26);
        }
        y += Px(16);
        ContentH = y + ScrollY;
        DrawBar(g);
    }

    private int LongText(Graphics g, string text, int x, int y, int w, int maxLines, string? key, Action? toggle)
    {
        var lines = Theme.WrapLines(text, Theme.Body, w);
        int lh = Theme.LineHeight(Theme.Body);
        int n = Math.Min(lines.Count, maxLines);
        for (int i = 0; i < n; i++)
        {
            int ly = y + i * lh;
            if (ly + lh < 0 || ly > Height) continue;
            Theme.Text(g, lines[i], Theme.Body, new Rectangle(x, ly, w, lh), Theme.Navy);
        }
        y += n * lh + Px(6);
        if (lines.Count > maxLines && key != null && toggle != null || key != null && maxLines == int.MaxValue && lines.Count > 28)
        {
            string t = maxLines == int.MaxValue ? "Свернуть" : "Читать полностью (" + Theme.Count(lines.Count, "строка", "строки", "строк") + ")";
            var r = new Rectangle(x, y, Theme.Measure(t, Theme.SmallBold).Width + Px(4), Px(22));
            Theme.Text(g, t, Theme.SmallBold, r, IsHover(key) ? Theme.TealDark : Theme.TealText);
            AddHit(r, key, toggle);
            y += Px(26);
        }
        return y + Px(10);
    }

    private int FileRow(Graphics g, OnlineMod m, OnlineFile f, int x, int y, int w)
    {
        int h = Px(58) + (f.Description.Length > 0 ? Theme.LineHeight(Theme.Small) : 0);
        var r = new Rectangle(x, y, w, h);
        Theme.FillRound(g, r, Px(8), Theme.Paper);
        Theme.StrokeRound(g, r, Px(8), Theme.Line, Math.Max(1f, S));
        string bt = f.Installable ? "Установить" : "Открыть";
        int bw = ButtonW(this, bt, f.Installable ? Theme.GDownload : Theme.GOpen);
        int tx = r.X + Px(12), tr = r.Right - Px(12) - bw - Px(10);
        string title = f.Name.Length > 0 ? f.Name : f.Shown;
        Theme.Text(g, title, Theme.Strong, new Rectangle(tx, r.Y + Px(7), tr - tx, Px(22)), Theme.Navy, TextFormatFlags.EndEllipsis);
        var meta = new List<string>();
        if (f.Version.Length > 0) meta.Add("v" + f.Version.TrimStart('v', 'V'));
        if (f.Category.Length > 0) meta.Add(f.CategoryText);
        if (f.Size > 0) meta.Add(Theme.FileSize(f.Size));
        if (f.Date != default) meta.Add(f.Date.ToString("dd.MM.yyyy"));
        if (f.Downloads > 0) meta.Add("↓ " + Num(f.Downloads));
        if (f.FileName.Length > 0 && f.FileName != title) meta.Add(f.FileName);
        Theme.Text(g, string.Join("  ·  ", meta), Theme.Small, new Rectangle(tx, r.Y + Px(30), tr - tx, Px(18)), Theme.Hint, TextFormatFlags.EndEllipsis);
        if (f.Description.Length > 0)
            Theme.Text(g, f.Description.Replace('\n', ' '), Theme.Small, new Rectangle(tx, r.Y + Px(48), tr - tx, Px(18)), Theme.NavySoft, TextFormatFlags.EndEllipsis);
        string key = "f:" + (f.NexusFileId > 0 ? f.NexusFileId.ToString() : f.Url);
        bool busy = Busy != null;
        var ff = f;
        Button(g, r.Right - Px(12) - bw, r.Y + (h - Px(32)) / 2, bt, f.Installable ? Theme.GDownload : Theme.GOpen, key,
            f.Installable ? () => InstallFile?.Invoke(ff) : () => Link?.Invoke(m.FilesPage), f.Installable && !f.IsOld, 
            f.Installable ? "Скачать " + f.Shown + " и поставить в Mods" : "Такой архив (" + System.IO.Path.GetExtension(f.FileName) + ") менеджер не распаковывает — скачайте со страницы", !busy || !f.Installable);
        return y + h + Px(8);
    }
}

internal sealed class OnlineForm : Form
{
    private readonly OnlineHub _hub;
    private readonly IOnlineHost _host;
    private readonly TextField _search = new("Поиск: название, автор, описание", Theme.GSearch);
    private readonly Segmented _source = new();
    private readonly Segmented _sort = new();
    private readonly PillButton _refresh = new("", Look.Quiet, Theme.GRefresh) { IconOnly = true };
    private readonly PillButton _nexus = new("Nexus", Look.Quiet, Theme.GSettings);
    private readonly PillButton _addRepo = new("", Look.Quiet, Theme.GAdd) { IconOnly = true };
    private readonly OnlineList _list;
    private readonly OnlineDetail _detail;
    private readonly StatusLine _status = new();
    private readonly Panel _top = new();
    private CancellationTokenSource? _job;
    private int _detailsGen;
    private string _statusSig = "";
    private ContextMenuStrip? _menu;
    private bool _explainedNexus;

    public OnlineForm(OnlineHub hub, IOnlineHost host)
    {
        _hub = hub; _host = host;
        _list = new OnlineList(hub);
        _detail = new OnlineDetail(hub);
        Text = "Моды из интернета — SR2 Mod Manager";
        Font = Theme.Body;
        BackColor = Theme.Cream;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterParent;
        float s = DeviceDpi / 96f;
        ClientSize = new Size((int)(1120 * s), (int)(740 * s));
        MinimumSize = new Size((int)(820 * s), (int)(520 * s));
        try
        {
            using var ico = typeof(OnlineForm).Assembly.GetManifestResourceStream("app.ico");
            if (ico != null) Icon = new Icon(ico);
        }
        catch { }

        _top.BackColor = Theme.Cream;
        _source.Items.Add(new Segmented.Item("Все", null, "Nexus Mods и GitHub"));
        _source.Items.Add(new Segmented.Item("Nexus", null, "nexusmods.com/slimerancher2"));
        _source.Items.Add(new Segmented.Item("GitHub", null, "Репозитории модов Slime Rancher 2 с релизами"));
        _source.Items.Add(new Segmented.Item("Установленные", null, "Моды из папки Mods, которые нашлись в интернете"));
        _source.Items.Add(new Segmented.Item("Обновления", null, "Есть версия новее установленной", Tone.Info));
        _sort.Items.Add(new Segmented.Item("Популярные", null, "По загрузкам (Nexus) и звёздам (GitHub)"));
        _sort.Items.Add(new Segmented.Item("Свежие", null, "Недавно обновлённые"));
        _sort.Items.Add(new Segmented.Item("А–Я", null, "По названию"));
        _refresh.Tip = "Обновить списки с Nexus Mods и GitHub";
        _addRepo.Tip = "Добавить репозиторий GitHub с модом (owner/repo или ссылка)";
        foreach (var c in new Control[] { _search, _source, _sort, _refresh, _nexus, _addRepo }) { c.BackColor = Theme.Cream; _top.Controls.Add(c); }
        Controls.Add(_top);
        Controls.Add(_list);
        Controls.Add(_detail);
        Controls.Add(_status);
        _status.Square = true;

        _search.Changed += () => Rebuild(false);
        _source.Changed += _ => Rebuild(false);
        _sort.Changed += _ => Rebuild(false);
        _refresh.Click += async (_, _) => await Reload(true);
        _nexus.Click += (_, _) => NexusMenu();
        _addRepo.Click += async (_, _) => await AddRepo();
        _list.Picked += m => OpenDetails(m, false);
        _list.Context += (m, p) => ItemMenu(m, p);
        _detail.InstallBest += () => { var f = OnlineDetail.BestFile(_detail.Info); if (_detail.Mod != null && f != null) _ = Install(_detail.Mod, f); };
        _detail.InstallFile += f => { if (_detail.Mod != null) _ = Install(_detail.Mod, f); };
        _detail.Link += url => _host.OpenLink(url);
        _detail.Retry += () => { if (_detail.Mod != null) OpenDetails(_detail.Mod, true); };
        _detail.ShowInList += () => { if (_detail.Installed != null) _host.ShowInstalled(_detail.Installed.Id); };
        _detail.Cancel += () => _job?.Cancel();
        _list.Badge = BadgeFor;
        _hub.Changed += OnHubChanged;
        FormClosed += (_, _) => { _hub.Changed -= OnHubChanged; _job?.Cancel(); };
        if (Anim.Enabled) Opacity = 0; // окно мягко проявляется (Anim.FadeIn в Shown)
        Shown += async (_, _) => { Anim.FadeIn(this); _search.Box.Focus(); Rebuild(false); await Reload(false); };
        SyncNexusButton();
    }

    private void OnHubChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(new Action(OnHubChanged)); } catch { } return; }
        Rebuild(true);
        UpdateStatus();
        if (_detail.Mod != null) { _detail.Info = _hub.CachedDetails(_detail.Mod) ?? _detail.Info; SyncDetailState(); _detail.Invalidate(); }
    }

    /// Показать мод по имени (из главного окна: «найти в интернете»).
    public void Find(string text)
    {
        _search.Text = text;
        _source.Selected = 0;
        Rebuild(false);
        if (_list.Items.Count > 0) _list.Pick(_list.Items[0]);
    }

    public void ShowMod(OnlineMod m)
    {
        var x = _hub.All.FirstOrDefault(i => i.Key == m.Key) ?? m;
        _search.Text = "";
        _source.Selected = 0;
        Rebuild(false);
        if (!_list.Items.Contains(x)) { _list.Items.Insert(0, x); _list.SetItems(_list.Items, false); }
        _list.Pick(x);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        float s = DeviceDpi / 96f;
        int P(float v) => (int)Math.Round(v * s);
        int W = ClientSize.Width, H = ClientSize.Height;
        // две строки: поиск и кнопки; под ними — источник (Все / Nexus / GitHub / Установленные / Обновления) и сортировка
        int row = P(46), topH = P(12) + row * 2 + P(2), statusH = P(36);
        _top.SetBounds(0, 0, W, topH);
        int x = P(14), y = P(12), h = P(34);
        int right = W - P(14);
        _nexus.Height = h; _nexus.Width = _nexus.PreferredWidth(); right -= _nexus.Width; _nexus.Location = new Point(right, y);
        _addRepo.Size = new Size(h, h); right -= h + P(6); _addRepo.Location = new Point(right, y);
        _refresh.Size = new Size(h, h); right -= h + P(6); _refresh.Location = new Point(right, y);
        _search.SetBounds(x, y, Math.Max(P(120), right - P(10) - x), h);
        int y2 = y + row;
        _sort.Height = h; _sort.Width = _sort.PreferredWidth(); _sort.Location = new Point(W - P(14) - _sort.Width, y2);
        _source.Height = h; _source.Width = _source.PreferredWidth(); _source.Location = new Point(x, y2);
        _sort.Visible = _source.Right + P(10) <= _sort.Left;
        _source.Visible = true;
        int listW = Math.Max(P(360), (int)(W * 0.42));
        _list.SetBounds(P(6), topH, listW, H - topH - statusH);
        _detail.SetBounds(P(6) + listW + P(6), topH, W - listW - P(18), H - topH - statusH);
        _status.SetBounds(0, H - statusH, W, statusH);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Down: _list.MoveSel(1); return true;
            case Keys.Up: _list.MoveSel(-1); return true;
            case Keys.PageDown: _list.MoveSel(6); return true;
            case Keys.PageUp: _list.MoveSel(-6); return true;
            case Keys.Control | Keys.F: _search.Box.Focus(); _search.Box.SelectAll(); return true;
            case Keys.F5: _ = Reload(true); return true;
            case Keys.Enter when _detail.Mod != null && !_search.IsFocused:
            {
                var f = OnlineDetail.BestFile(_detail.Info);
                if (f != null) _ = Install(_detail.Mod!, f);
                return true;
            }
            case Keys.Escape:
                if (_search.Text.Length > 0) { _search.Text = ""; return true; }
                Close(); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ───────── данные ─────────

    private async Task Reload(bool force)
    {
        UpdateStatus();
        await _hub.Refresh(force, _host.GitHubRepos);
        Rebuild(true);
        UpdateStatus();
        if (_list.Selected == null && _list.Items.Count > 0) _list.Pick(_list.Items[0]);
        try { await _hub.RefreshInstalledVersions(_host.InstalledMods); } catch { }
    }

    // метки карточек считаются один раз на пересборку списка, а не на каждом кадре прокрутки
    private Dictionary<string, (string Text, Tone Tone)?> _badges = new();

    private object? _badgesFor;

    private (string Text, Tone Tone)? BadgeFor(OnlineMod m)
    {
        var mods = _host.InstalledMods;
        if (!ReferenceEquals(mods, _badgesFor)) { _badges.Clear(); _badgesFor = mods; } // список модов перечитан
        if (_badges.TryGetValue(m.Key, out var b)) return b;
        return _badges[m.Key] = ComputeBadge(m);
    }

    private (string Text, Tone Tone)? ComputeBadge(OnlineMod m)
    {
        var inst = _hub.InstalledFor(m, _host.InstalledMods);
        if (inst == null) return null;
        var u = _hub.UpdateFrom(inst, m);
        if (u != null) return ("обновление v" + u.Version.TrimStart('v', 'V'), Tone.Info);
        return ("установлен", Tone.Ok);
    }

    private void Rebuild(bool keepScroll)
    {
        _badges = new Dictionary<string, (string Text, Tone Tone)?>();
        var all = _hub.All.ToList();
        var installed = _host.InstalledMods;
        int ups = 0;
        var instKeys = new HashSet<string>();
        var updKeys = new HashSet<string>();
        foreach (var m in installed)
        {
            var om = _hub.Match(m);
            if (om == null) continue;
            instKeys.Add(om.Key);
            if (_hub.UpdateFor(m) != null) { updKeys.Add(om.Key); ups++; }
            if (_hub.Twin(m) is { } tw)
            {
                instKeys.Add(tw.Key);
                if (_hub.UpdateFrom(m, tw) != null) updKeys.Add(tw.Key);
            }
        }
        _source.Items[1].Badge = _hub.Nexus.Count > 0 ? _hub.Nexus.Count.ToString() : null;
        _source.Items[2].Badge = _hub.GitHub.Count > 0 ? _hub.GitHub.Count.ToString() : null;
        _source.Items[3].Badge = instKeys.Count > 0 ? instKeys.Count.ToString() : null;
        _source.Items[4].Badge = ups > 0 ? ups.ToString() : null;
        _source.Invalidate();
        PerformLayout(); // ширина переключателя зависит от счётчиков

        IEnumerable<OnlineMod> q = _source.Selected switch
        {
            1 => all.Where(m => m.Source == "nexus"),
            2 => all.Where(m => m.Source == "github"),
            3 => all.Where(m => instKeys.Contains(m.Key)),
            4 => all.Where(m => updKeys.Contains(m.Key)),
            _ => all,
        };
        var words = (_search.Text ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0)
            q = q.Where(m =>
            {
                string hay = (m.Name + " " + m.Summary + " " + m.Author + " " + m.Repo + " " + m.Category).ToLowerInvariant();
                return words.All(hay.Contains);
            });
        q = _sort.Selected switch
        {
            1 => q.OrderByDescending(m => m.Updated),
            2 => q.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => q.OrderByDescending(m => m.Source == "nexus" ? m.Downloads : m.Stars * 60L).ThenBy(m => m.Name),
        };
        var items = q.ToList();
        if (all.Count == 0)
        {
            _list.Empty = _hub.Loading ? "Загружаю списки модов…" : "Списки не загрузились";
            _list.EmptySub = _hub.Loading ? "Nexus Mods и GitHub — обычно пара секунд." : string.Join("\n", new[] { _hub.NexusError, _hub.GitHubError }.Where(e => e != null)) + "\nПроверьте интернет и нажмите «Обновить» (F5).";
        }
        else
        {
            _list.Empty = "Ничего не нашлось";
            _list.EmptySub = _source.Selected == 4 ? "Обновлений для установленных модов нет — всё свежее." : _source.Selected == 3 ? "Установленные моды не нашлись на Nexus и GitHub." : "Попробуйте другое слово или источник «Все».";
        }
        var sel = _list.Selected;
        _list.SetItems(items, keepScroll);
        if (sel != null) _list.Selected = items.FirstOrDefault(i => i.Key == sel.Key) ?? sel;
        if (_list.Selected != null) _list.EnsureVisible(_list.Selected);
    }

    private async void OpenDetails(OnlineMod m, bool force)
    {
        int gen = ++_detailsGen;
        _detail.Show(m, false);
        _detail.Info = force ? null : _hub.CachedDetails(m);
        _detail.Error = null;
        _detail.Loading = true;
        SyncDetailState();
        try
        {
            var d = await _hub.Details(m, force);
            if (gen != _detailsGen) return;
            _detail.Info = d;
        }
        catch (Exception e)
        {
            if (gen != _detailsGen) return;
            if (_detail.Info == null) _detail.Error = OnlineHub.Friendly(e);
        }
        _detail.Loading = false;
        SyncDetailState();
        _detail.Invalidate();
        _list.Invalidate();
    }

    private void SyncDetailState()
    {
        _badges.Clear();
        var m = _detail.Mod;
        _detail.Installed = m == null ? null : _hub.InstalledFor(m, _host.InstalledMods);
        _detail.NewVersion = _detail.Installed == null || m == null ? null : _hub.UpdateFrom(_detail.Installed, m);
    }

    // ───────── установка ─────────

    private async Task Install(OnlineMod m, OnlineFile f)
    {
        if (_job != null) { SetStatus(Tone.Warn, "Уже идёт скачивание — дождитесь его или отмените."); return; }
        var cts = _job = new CancellationTokenSource();
        _detail.Busy = f;
        _detail.BusyPart = -1;
        _detail.BusyText = "Скачиваю " + f.Shown + "…";
        _detail.Invalidate();
        SetStatus(Tone.Info, "Скачиваю " + f.Shown + "…", ("Отмена", () => cts.Cancel()));
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            if (IsDisposed) return;
            _detail.BusyPart = p.Total > 0 ? (double)p.Done / p.Total : -1;
            _detail.BusyText = (p.Total > 0 ? (int)(100.0 * p.Done / p.Total) + "% · " + Theme.FileSize(p.Done) + " из " + Theme.FileSize(p.Total) : Theme.FileSize(p.Done)) + " · " + f.Shown;
            _detail.Invalidate();
        });
        string? err;
        try { err = await _host.InstallOnline(m, f, progress, cts.Token); }
        catch (OperationCanceledException) { err = "отменено"; }
        catch (Exception e) { err = OnlineHub.Friendly(e); }
        _job = null;
        _detail.Busy = null;
        if (IsDisposed) return;
        SyncDetailState();
        Rebuild(true);
        _detail.Invalidate();
        if (err == null) SetStatus(Tone.Ok, "Установлен «" + m.Name + "»" + (f.Version.Length > 0 ? " v" + f.Version.TrimStart('v', 'V') : "") + ". Включится вместе с остальными модами при запуске игры.",
            ("Показать в списке", () => { if (_detail.Installed != null) _host.ShowInstalled(_detail.Installed.Id); }));
        else if (err == "отменено") SetStatus(Tone.Neutral, "Скачивание отменено.");
        else if (err.StartsWith("browser:", StringComparison.Ordinal)) SetStatus(Tone.Info, err.Substring(8));
        else SetStatus(Tone.Error, "Не получилось: " + err);
    }

    // ───────── Nexus: ключ, ссылки nxm ─────────

    private void SyncNexusButton()
    {
        _nexus.Text = _hub.HasKey ? (_hub.User != null ? "Nexus: " + _hub.User.Name + (_hub.User.Premium ? " ★" : "") : "Nexus: ключ есть") : "Nexus: войти";
        _nexus.Tip = _hub.HasKey
            ? (_hub.User?.Premium == true ? "Premium: файлы с Nexus скачиваются прямо здесь" : "Без Premium Nexus отдаёт файлы только через кнопку на сайте («Mod Manager Download») — менеджер подхватит её сам")
            : "Личный API-ключ Nexus Mods: чтобы скачивать с Nexus прямо из менеджера";
        PerformLayout();
        _nexus.Invalidate();
    }

    private void NexusMenu()
    {
        _menu?.Dispose();
        var menu = _menu = Menus.Create(this);
        if (_hub.HasKey)
        {
            Menus.Add(menu, _hub.User != null ? "Вошли как " + _hub.User.Name + (_hub.User.Premium ? " (Premium)" : " (без Premium)") : "Ключ сохранён — проверить", Theme.GCheck, async () => await CheckKey(_hub.ApiKey, true));
            Menus.Add(menu, "Заменить ключ…", Theme.GRename, async () => await EnterKey());
            Menus.Add(menu, "Удалить ключ", Theme.GDelete, () => { _hub.SetKey(""); SyncNexusButton(); SetStatus(Tone.Ok, "Ключ Nexus удалён."); });
        }
        else Menus.Add(menu, "Ввести API-ключ…", Theme.GSettings, async () => await EnterKey());
        Menus.Add(menu, "Открыть страницу ключей на Nexus", Theme.GOpen, () => _host.OpenLink(OnlineHub.ApiKeyPage));
        Menus.Separator(menu);
        bool ours = OnlineHub.NxmIsOurs();
        string? other = ours ? null : OnlineHub.NxmHandler();
        Menus.Add(menu, ours ? "Кнопка «Mod Manager Download» на Nexus → сюда ✓" : "Принимать «Mod Manager Download» с сайта Nexus", ours ? Theme.GCheck : Theme.GDownload, () =>
        {
            if (ours) { var e = OnlineHub.UnregisterNxm(); SetStatus(e == null ? Tone.Ok : Tone.Error, e == null ? "Ссылки nxm:// больше не открываются менеджером." : "Не получилось: " + e); return; }
            if (other != null && Dialogs.Ask(this, "Ссылки nxm:// уже открывает другая программа", other + "\n\nПеренаправить их в SR2 Mod Manager? Вернуть можно в той программе (Vortex, Mod Organizer) или здесь же.",
                    new[] { "Перенаправить", "Отмена" }, 0, Tone.Warn, 1) != 0) return;
            var err = OnlineHub.RegisterNxm();
            SetStatus(err == null ? Tone.Ok : Tone.Error, err == null ? "Готово: кнопка «Mod Manager Download» на Nexus теперь скачивает моды прямо в менеджер." + (_hub.HasKey ? "" : " Нужен ещё API-ключ.") : "Не получилось: " + err);
        });
        menu.Show(_nexus, new Point(_nexus.Width, _nexus.Height + 4), ToolStripDropDownDirection.BelowLeft);
    }

    private async Task<bool> EnterKey()
    {
        string? key = Dialogs.Prompt(this, "API-ключ Nexus Mods", "Скопируйте «Personal API Key» со страницы ключей Nexus (кнопка ниже откроет её):", "", "Проверить");
        if (key == null) return false;
        return await CheckKey(key, true);
    }

    private async Task<bool> CheckKey(string key, bool save)
    {
        SetStatus(Tone.Info, "Проверяю ключ на Nexus Mods…");
        try
        {
            var u = await _hub.ValidateKey(key);
            if (save) { _hub.SetKey(key); _hub.User = u; }
            SyncNexusButton();
            SetStatus(Tone.Ok, "Nexus Mods: " + u.Name + (u.Premium ? " — Premium, файлы скачиваются прямо здесь." : " — без Premium. Файлы Nexus отдаёт через кнопку на сайте; включите «Mod Manager Download» в меню Nexus, и менеджер подхватит загрузку."));
            return true;
        }
        catch (Exception e) { SetStatus(Tone.Error, "Ключ не подошёл: " + OnlineHub.Friendly(e)); return false; }
    }

    /// Nexus без Premium: файл — через сайт. Объяснить один раз за сеанс.
    public bool ExplainNexusBrowser(bool nxm)
    {
        if (_explainedNexus) return true;
        _explainedNexus = true;
        string text = nxm
            ? "Nexus Mods отдаёт файлы прямо в программы только с Premium. Сейчас откроется страница файла — нажмите «Slow download». Браузер спросит, открыть ли SR2 Mod Manager, — разрешите, и мод скачается и установится сам."
            : "Nexus Mods отдаёт файлы прямо в программы только с Premium. Сейчас откроется страница файла — нажмите «Slow download». Когда файл появится в «Загрузках», менеджер сам его установит (окно можно не закрывать).";
        return Dialogs.Ask(this, "Скачивание через сайт Nexus", text, new[] { "Открыть страницу", "Отмена" }, 0, Tone.Info, 1) == 0;
    }

    // ───────── GitHub: свои репозитории ─────────

    private async Task AddRepo()
    {
        string? s = Dialogs.Prompt(this, "Репозиторий GitHub", "Ссылка или owner/repo — моды берутся из релизов репозитория:", "", "Добавить");
        if (s == null) return;
        var m = System.Text.RegularExpressions.Regex.Match(s.Trim(), @"(?:github\.com/)?([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)");
        if (!m.Success) { SetStatus(Tone.Error, "Не похоже на репозиторий GitHub: " + s); return; }
        string repo = m.Groups[1].Value.TrimEnd('/');
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
        var list = _host.GitHubRepos;
        if (!list.Contains(repo, StringComparer.OrdinalIgnoreCase)) { list.Add(repo); _host.SaveGitHubRepos(list); }
        SetStatus(Tone.Info, "Добавляю " + repo + "…");
        await _hub.Refresh(true, list);
        var found = _hub.FindRepo(repo);
        if (found != null) { ShowMod(found); SetStatus(Tone.Ok, "Добавлен " + repo + "."); }
        else SetStatus(Tone.Error, "Репозиторий " + repo + " не найден" + (_hub.GitHubError != null ? ": " + _hub.GitHubError : "."));
    }

    private void ItemMenu(OnlineMod m, Point p)
    {
        _menu?.Dispose();
        var menu = _menu = Menus.Create(this);
        Menus.Add(menu, "Открыть на " + m.SourceName, Theme.GOpen, () => _host.OpenLink(m.Page));
        Menus.Add(menu, "Скопировать ссылку", Theme.GCopy, () => { try { Clipboard.SetText(m.Page); } catch { } });
        if (m.Source == "github" && _host.GitHubRepos.Contains(m.Repo, StringComparer.OrdinalIgnoreCase))
            Menus.Add(menu, "Убрать из своих репозиториев", Theme.GDelete, async () =>
            {
                var l = _host.GitHubRepos.Where(r => !r.Equals(m.Repo, StringComparison.OrdinalIgnoreCase)).ToList();
                _host.SaveGitHubRepos(l);
                await _hub.Refresh(true, l);
            });
        menu.Show(_list, p);
    }

    // ───────── строка состояния ─────────

    private Tone _stTone;
    private string _stText = "";
    private (string, Action)[] _stActs = Array.Empty<(string, Action)>();
    private DateTime _stAt;

    public void SetStatus(Tone tone, string text, params (string, Action)[] acts)
    {
        _stTone = tone; _stText = text; _stActs = acts; _stAt = DateTime.Now;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (IsDisposed) return;
        Tone t; string msg; (string, Action)[] acts;
        if (_stText.Length > 0 && (_job != null || DateTime.Now - _stAt < TimeSpan.FromSeconds(25) || _stTone == Tone.Error)) { t = _stTone; msg = _stText; acts = _stActs; }
        else if (_hub.Loading) { t = Tone.Info; msg = "Загружаю списки модов с Nexus Mods и GitHub…"; acts = Array.Empty<(string, Action)>(); }
        else
        {
            var errs = new[] { _hub.NexusError != null ? "Nexus: " + _hub.NexusError : null, _hub.GitHubError != null ? "GitHub: " + _hub.GitHubError : null }.Where(e => e != null).ToList();
            if (errs.Count > 0) { t = Tone.Warn; msg = string.Join("   •   ", errs!); acts = new (string, Action)[] { ("Повторить", () => _ = Reload(true)) }; }
            else
            {
                t = Tone.Neutral;
                string when = _hub.NexusAt == default ? "" : " · обновлено " + (DateTime.Now - _hub.NexusAt).TotalMinutes switch { < 1 => "только что", var mi => Theme.Ago(TimeSpan.FromMinutes(mi)) + " назад" };
                msg = "Nexus Mods: " + _hub.Nexus.Count + " · GitHub: " + _hub.GitHub.Count + when + "   ·   ↑↓ — выбрать, Enter — установить, Ctrl+F — поиск, F5 — обновить";
                acts = Array.Empty<(string, Action)>();
            }
        }
        string sig = (int)t + msg + string.Join(",", acts.Select(a => a.Item1));
        if (sig == _statusSig) return;
        _statusSig = sig;
        _status.Set(t, msg, null, acts);
    }
}
