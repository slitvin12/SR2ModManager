// NexusArt.cs — картинки модов из справочника (KnownMods) со страниц Nexus Mods. Встроены в лаунчер ресурсами
// nexus.<id>.jpg (384×216, собирает tools/nexus_art.py) — сеть не нужна. В списке значок — центр картинки
// (если у мода нет своего), в подробностях — картинка целиком. Права на картинки — у авторов модов (nexus\SOURCES.txt).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

namespace SR2ModManager.Launcher;

internal static class NexusArt
{
    private static readonly object Lock = new();
    private static readonly Dictionary<int, Bitmap?> Pictures = new();
    private const int Keep = 12;   // распакованных картинок в памяти (~330 КБ каждая)

    /// Байты JPEG для мода с этим id Nexus; null — картинки нет.
    public static byte[]? Bytes(int nexusId)
    {
        if (nexusId <= 0) return null;
        try
        {
            using var s = typeof(NexusArt).Assembly.GetManifestResourceStream("nexus." + nexusId + ".jpg");
            if (s == null) return null;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }

    public static bool Has(int nexusId)
    {
        if (nexusId <= 0) return false;
        var info = typeof(NexusArt).Assembly.GetManifestResourceInfo("nexus." + nexusId + ".jpg");
        return info != null;
    }

    /// Картинка целиком (для подробностей); null — нет. Несколько последних держим в памяти.
    public static Bitmap? Picture(int nexusId)
    {
        lock (Lock)
        {
            if (Pictures.TryGetValue(nexusId, out var have)) return have;
            Bitmap? bmp = null;
            var data = Bytes(nexusId);
            if (data != null)
            {
                try
                {
                    using var ms = new MemoryStream(data);
                    using var img = Image.FromStream(ms, false, true);
                    bmp = new Bitmap(img);   // копия — не зависит от потока
                }
                catch { bmp = null; }
            }
            if (Pictures.Count >= Keep)
            {
                foreach (var b in Pictures.Values) b?.Dispose();
                Pictures.Clear();
            }
            Pictures[nexusId] = bmp;
            return bmp;
        }
    }
}
