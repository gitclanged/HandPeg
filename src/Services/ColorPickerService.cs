using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using HandPegApp.Models;
using HandPegApp.Views;

namespace HandPegApp.Services;

/// <summary>Configuration for <see cref="ColorPickerService.Pick"/>.</summary>
public sealed record ColorPickerOptions
{
    public Color InitialColor { get; init; } = Colors.White;

    public bool SupportsAlpha { get; init; }

    /// <summary>Optional companion color (e.g. caption outline or text fill) for live WCAG 2.1 contrast evaluation.</summary>
    public Color? CompanionContrastColor { get; init; }

    /// <summary>Optional deduplicated palette of colors currently used in the active project/style.</summary>
    public IReadOnlyList<Color>? ProjectPaletteColors { get; init; }

    /// <summary>Optional triggering swatch or button beside which the picker anchors (WorkArea-clamped).</summary>
    public FrameworkElement? AnchorElement { get; init; }

    /// <summary>Real-time preview callback invoked while editing; called with <see cref="InitialColor"/> on Esc/Cancel.</summary>
    public Action<Color>? OnLivePreview { get; init; }

    public string Title { get; init; } = "Color Picker";
}

/// <summary>Persisted recent and user-saved color swatches stored in <c>Settings\color-swatches.json</c>.</summary>
public sealed class ColorSwatchStore
{
    public const int MaxRecents = 16;
    public const int MaxSaved = 24;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly string[] DefaultSavedHex =
    [
        "#EBEBEB", "#777777", "#101010", "#00B140",
        "#0047BB", "#FFE600", "#FF4A1C", "#22E6FF",
    ];

    public List<string> Recents { get; set; } = [];

    public List<string> SavedSwatches { get; set; } = [];

    /// <summary>Loads swatches from <paramref name="path"/>; seeds curated NLE defaults when the file does not exist.</summary>
    public static ColorSwatchStore LoadFrom(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var read = JsonSerializer.Deserialize<ColorSwatchStore>(File.ReadAllText(path));
                if (read is not null)
                {
                    read.Sanitize();
                    return read;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write($"Color swatches could not be read from {path}; using defaults", ex);
        }

        return new ColorSwatchStore { SavedSwatches = [.. DefaultSavedHex] };
    }

    public void SaveTo(string path)
    {
        Sanitize();
        try
        {
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions), durable: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"Color swatches could not be saved to {path}", ex);
        }
    }

    public void RecordRecent(SrgbColor color, bool includeAlpha)
    {
        var hex = ColorSpaces.FormatHex(color, includeAlpha && color.A < 255);
        Recents.RemoveAll(item => string.Equals(item, hex, StringComparison.OrdinalIgnoreCase));
        Recents.Insert(0, hex);
        if (Recents.Count > MaxRecents)
            Recents.RemoveRange(MaxRecents, Recents.Count - MaxRecents);
    }

    public bool AddSaved(SrgbColor color, bool includeAlpha)
    {
        var hex = ColorSpaces.FormatHex(color, includeAlpha && color.A < 255);
        if (SavedSwatches.Any(item => string.Equals(item, hex, StringComparison.OrdinalIgnoreCase)))
            return false;
        SavedSwatches.Insert(0, hex);
        if (SavedSwatches.Count > MaxSaved)
            SavedSwatches.RemoveRange(MaxSaved, SavedSwatches.Count - MaxSaved);
        return true;
    }

    public bool RemoveSaved(string hex) =>
        SavedSwatches.RemoveAll(item => string.Equals(item, hex, StringComparison.OrdinalIgnoreCase)) > 0;

    private void Sanitize()
    {
        Recents = CleanList(Recents, MaxRecents);
        SavedSwatches = CleanList(SavedSwatches, MaxSaved);
    }

    private static List<string> CleanList(List<string>? items, int max)
    {
        var result = new List<string>();
        if (items is null)
            return result;
        foreach (var item in items)
        {
            if (!ColorSpaces.TryParseHex(item, out var parsed, out var hasAlpha))
                continue;
            var normalized = ColorSpaces.FormatHex(parsed, hasAlpha && parsed.A < 255);
            if (!result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(normalized);
                if (result.Count >= max)
                    break;
            }
        }

        return result;
    }
}

/// <summary>
/// Unified entry point for HandPeg's dark WPF NLE color picker, managing persisted recent/saved swatches,
/// live preview callbacks with cancel-revert, and WorkArea-clamped anchoring beside triggering controls.
/// </summary>
public static class ColorPickerService
{
    private static readonly Lock StoreGate = new();
    private static ColorSwatchStore? _store;

    /// <summary>Path to persisted color swatches under the active Settings folder (respects HANDPEG_DATA_DIR / portable).</summary>
    public static string SwatchesFilePath => Path.Combine(AppPaths.Settings, "color-swatches.json");

    public static Color ToMediaColor(SrgbColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    public static SrgbColor FromMediaColor(Color c) => new(c.R, c.G, c.B, c.A);

    /// <summary>Returns a thread-safe snapshot of persisted recent and saved swatches (lazy-loaded on first open).</summary>
    internal static (IReadOnlyList<string> Recents, IReadOnlyList<string> Saved) GetSwatches()
    {
        lock (StoreGate)
        {
            _store ??= ColorSwatchStore.LoadFrom(SwatchesFilePath);
            return ([.. _store.Recents], [.. _store.SavedSwatches]);
        }
    }

    internal static void RecordRecent(SrgbColor color, bool includeAlpha)
    {
        lock (StoreGate)
        {
            _store ??= ColorSwatchStore.LoadFrom(SwatchesFilePath);
            _store.RecordRecent(color, includeAlpha);
            _store.SaveTo(SwatchesFilePath);
        }
    }

    internal static IReadOnlyList<string> AddSavedSwatch(SrgbColor color, bool includeAlpha)
    {
        lock (StoreGate)
        {
            _store ??= ColorSwatchStore.LoadFrom(SwatchesFilePath);
            if (_store.AddSaved(color, includeAlpha))
                _store.SaveTo(SwatchesFilePath);
            return [.. _store.SavedSwatches];
        }
    }

    internal static IReadOnlyList<string> RemoveSavedSwatch(string hex)
    {
        lock (StoreGate)
        {
            _store ??= ColorSwatchStore.LoadFrom(SwatchesFilePath);
            if (_store.RemoveSaved(hex))
                _store.SaveTo(SwatchesFilePath);
            return [.. _store.SavedSwatches];
        }
    }

    /// <summary>Clears cached swatch store so tests can point at an isolated file.</summary>
    internal static void ResetCacheForTests()
    {
        lock (StoreGate)
            _store = null;
    }

    /// <summary>Opens the unified NLE color picker modal to <paramref name="owner"/>; returns the chosen color or null on cancel.</summary>
    public static Color? Pick(Window? owner, ColorPickerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var resolvedOwner = owner ?? (options.AnchorElement is not null ? Window.GetWindow(options.AnchorElement) : null)
            ?? Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
            ?? Application.Current?.MainWindow;

        var dialog = new NleColorPickerDialog(options);
        if (resolvedOwner is not null && resolvedOwner.IsVisible)
            dialog.Owner = resolvedOwner;

        var confirmed = dialog.ShowDialog() == true;
        if (!confirmed)
        {
            options.OnLivePreview?.Invoke(options.InitialColor);
            return null;
        }

        var chosen = dialog.SelectedColor;
        RecordRecent(FromMediaColor(chosen), options.SupportsAlpha);
        return chosen;
    }

    /// <summary>Convenience hex wrapper (#RRGGBB or #AARRGGBB) with live preview and optional contrast companion.</summary>
    public static string? PickHex(
        Window? owner,
        string? initialHex,
        Action<string>? onLivePreview = null,
        FrameworkElement? anchorElement = null,
        string? title = null,
        string? companionContrastHex = null,
        IEnumerable<string?>? projectPaletteHex = null,
        bool supportsAlpha = false)
    {
        var initial = ColorSpaces.TryParseHex(initialHex, out var parsedInitial, out var initialHasAlpha)
            ? ToMediaColor(supportsAlpha ? parsedInitial : parsedInitial with { A = 255 })
            : Colors.White;
        var includeAlpha = supportsAlpha || initialHasAlpha;

        Color? companion = ColorSpaces.TryParseHex(companionContrastHex, out var parsedComp)
            ? ToMediaColor(parsedComp)
            : null;

        var palette = CollectProjectColors(projectPaletteHex);

        var picked = Pick(owner, new ColorPickerOptions
        {
            InitialColor = initial,
            SupportsAlpha = supportsAlpha,
            CompanionContrastColor = companion,
            ProjectPaletteColors = palette.Count > 0 ? palette : null,
            AnchorElement = anchorElement,
            Title = string.IsNullOrWhiteSpace(title) ? "Color Picker" : title,
            OnLivePreview = onLivePreview is null
                ? null
                : c => onLivePreview(ColorSpaces.FormatHex(FromMediaColor(c), includeAlpha && supportsAlpha)),
        });

        return picked is { } finalColor
            ? ColorSpaces.FormatHex(FromMediaColor(finalColor), includeAlpha && supportsAlpha)
            : null;
    }

    /// <summary>Deduplicates valid hex strings from project styles/layers into a compact palette (max 12).</summary>
    public static IReadOnlyList<Color> CollectProjectColors(params IEnumerable<string?>?[] groups)
    {
        var seen = new HashSet<uint>();
        var list = new List<Color>();
        foreach (var group in groups)
        {
            if (group is null)
                continue;
            foreach (var hex in group)
            {
                if (!ColorSpaces.TryParseHex(hex, out var srgb))
                    continue;
                var key = ((uint)srgb.A << 24) | ((uint)srgb.R << 16) | ((uint)srgb.G << 8) | srgb.B;
                if (seen.Add(key))
                {
                    list.Add(ToMediaColor(srgb));
                    if (list.Count >= 12)
                        return list;
                }
            }
        }

        return list;
    }

    /// <summary>
    /// Computes a WorkArea-clamped top-left coordinate beside <paramref name="anchor"/> (in a common coordinate space:
    /// prefers right, then left, then below, then above, clamping strictly inside <paramref name="workArea"/>).
    /// </summary>
    internal static (double Left, double Top) ComputeAnchoredPosition(Rect anchor, Size dialogSize, Rect workArea, double gap = 8)
    {
        if (workArea.IsEmpty || workArea.Width <= 0 || workArea.Height <= 0)
            return (anchor.Right + gap, anchor.Top);

        double left;
        double top;
        if (anchor.Right + gap + dialogSize.Width <= workArea.Right)
        {
            left = anchor.Right + gap;
            top = anchor.Top;
        }
        else if (anchor.Left - gap - dialogSize.Width >= workArea.Left)
        {
            left = anchor.Left - gap - dialogSize.Width;
            top = anchor.Top;
        }
        else if (anchor.Bottom + gap + dialogSize.Height <= workArea.Bottom)
        {
            left = anchor.Left;
            top = anchor.Bottom + gap;
        }
        else if (anchor.Top - gap - dialogSize.Height >= workArea.Top)
        {
            left = anchor.Left;
            top = anchor.Top - gap - dialogSize.Height;
        }
        else
        {
            left = anchor.Right + gap;
            top = anchor.Top;
        }

        var maxLeft = Math.Max(workArea.Left, workArea.Right - dialogSize.Width);
        var maxTop = Math.Max(workArea.Top, workArea.Bottom - dialogSize.Height);
        left = Math.Clamp(left, workArea.Left, maxLeft);
        top = Math.Clamp(top, workArea.Top, maxTop);
        return (Math.Round(left), Math.Round(top));
    }
}
