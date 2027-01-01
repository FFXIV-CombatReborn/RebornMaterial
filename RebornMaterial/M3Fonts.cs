using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;

namespace RebornMaterial;

public enum M3Script : byte
{
	Japanese,
	Korean,
	ChineseSimplified,
	ChineseTraditional,
}

public readonly record struct M3ExtraGlyphs(M3Script Script, string Text);

public static class M3Fonts
{
	private sealed record ExtraGlyphSource(int FontNo, ushort[] Ranges);

	private static volatile ExtraGlyphSource? _extraGlyphs;
	private static string _extraGlyphsKey = string.Empty;

	internal static bool HasExtraGlyphs => _extraGlyphs != null;
	private const char BlankGlyph = '\u3000';
	private const int FullLanguageGlyphThreshold = 256;
	private const int GameFontCapacity = 6;
	private const int DefaultFontCapacity = 3;
	private const int MonoFontCapacity = 2;
	private const int IdleEvictionFrames = 60;

	private static readonly ushort[] DefaultFontGlyphRanges = [0x20, 0x7E, 0xA0, 0xFF, 0x2000, 0x206F, 0x20A0, 0x20CF, 0];

	private sealed class CachedFont(IFontHandle handle)
	{
		public IFontHandle Handle { get; } = handle;
		public int LastUsedFrame { get; set; }
		public int ResolvedFrame { get; set; } = -1;
		public ImFontPtr Resolved { get; set; }
	}

	private static readonly Dictionary<int, CachedFont> _handles = [];
	private static readonly Dictionary<int, CachedFont> _defaultHandles = [];
	private static readonly Dictionary<int, CachedFont> _monoHandles = [];

	private const int MinFontPx = 2;
	private const int MaxFontPx = 256;

	private static int FontKey(float size)
	{
		return float.IsFinite(size) ? Math.Clamp((int)MathF.Round(size / 2f) * 2, MinFontPx, MaxFontPx) : MinFontPx;
	}

	public static ImFontPtr GetFont(float size)
	{
		var key = FontKey(size);

		return Resolve(_handles, GameFontCapacity, key, static px => !HasExtraGlyphs
			? M3.PluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, px))
			: M3.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
			{
				var font = tk.AddGameGlyphs(new GameFontStyle(GameFontFamily.Axis, px), null, default);
				AttachExtraGlyphs(tk, font, px);
				tk.Font = font;
			})));
	}

	public static ImFontPtr GetDefaultFont(float scale)
	{
		var key = FontKey(M3.PluginInterface.UiBuilder.FontDefaultSizePx * scale);

		// AddDalamudDefaultFont also unconditionally attaches Dalamud's full language glyph range,
		// duplicating the CJK merge from AttachExtraGlyphs in every default font handle.
		return Resolve(_defaultHandles, DefaultFontCapacity, key, static px => M3.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(
			e => e.OnPreBuild(tk =>
			{
				var font = tk.AddDalamudAssetFont(Dalamud.DalamudAsset.NotoSansScMedium, new SafeFontConfig
				{
					SizePx = px,
					GlyphRanges = DefaultFontGlyphRanges,
				});
				tk.AddGameSymbol(new SafeFontConfig { SizePx = px, MergeFont = font });
				AttachExtraGlyphs(tk, font, px);
				tk.Font = font;
			})));
	}

	public static void SetExtraGlyphs(IEnumerable<M3ExtraGlyphs> sets)
	{
		var glyphs = new SortedDictionary<int, SortedSet<char>>();
		foreach (var set in sets)
		{
			if (string.IsNullOrEmpty(set.Text))
			{
				continue;
			}

			var fontNo = FontNumber(set.Script);
			if (!glyphs.TryGetValue(fontNo, out var chars))
			{
				chars = [];
				glyphs[fontNo] = chars;
			}

			foreach (var c in set.Text)
			{
				if (c > '\u007F' && !char.IsSurrogate(c))
				{
					_ = chars.Add(c);
				}
			}
		}

		SortedSet<char> merged = [];
		var mainFontNo = 0;
		var mainCount = 0;
		foreach (var (fontNo, chars) in glyphs)
		{
			if (chars.Count > mainCount)
			{
				mainFontNo = fontNo;
				mainCount = chars.Count;
			}

			merged.UnionWith(chars);
		}

		// Only expand the full script language range when a full translation table is present (not just display names),
		// so dynamically loaded strings such as duty or expansion names from game data are covered too.
		var includeFullLanguage = mainCount >= FullLanguageGlyphThreshold;
		var key = string.Empty;
		if (merged.Count > 0)
		{
			_ = merged.Add(BlankGlyph);
			key = $"{mainFontNo}:{(includeFullLanguage ? 1 : 0)}:{string.Concat(merged)}";
		}

		if (key == _extraGlyphsKey)
		{
			return;
		}

		_extraGlyphsKey = key;
		_extraGlyphs = merged.Count > 0 ? new ExtraGlyphSource(mainFontNo, BuildMergedRanges(mainFontNo, merged, includeFullLanguage)) : null;

		if (M3.IsInitialized)
		{
			DisposeAll();
		}
	}

	private static int FontNumber(M3Script script) => script switch
	{
		M3Script.Korean => 1,
		M3Script.ChineseSimplified => 2,
		M3Script.ChineseTraditional => 3,
		_ => 0,
	};

	private static ushort[] BuildMergedRanges(int fontNo, SortedSet<char> chars, bool includeFullLanguage)
	{
		if (!includeFullLanguage)
		{
			return ToRanges(chars);
		}

		var languageTag = fontNo switch
		{
			0 => "ja",
			1 => "ko",
			2 => "zh-hans",
			3 => "zh-hant",
			_ => "zh-hans",
		};
		return new FluentGlyphRangeBuilder().WithLanguage(languageTag).With(string.Concat(chars)).BuildExact();
	}

	private static ushort[] ToRanges(SortedSet<char> chars)
	{
		List<ushort> ranges = [];
		var start = -1;
		var end = -1;
		foreach (var c in chars)
		{
			if (start >= 0 && c == end + 1)
			{
				end = c;
				continue;
			}

			if (start >= 0)
			{
				ranges.Add((ushort)start);
				ranges.Add((ushort)end);
			}

			start = end = c;
		}

		if (start >= 0)
		{
			ranges.Add((ushort)start);
			ranges.Add((ushort)end);
		}

		ranges.Add(0);
		return [.. ranges];
	}

	private static void AttachExtraGlyphs(IFontAtlasBuildToolkitPreBuild tk, ImFontPtr font, float px)
	{
		if (_extraGlyphs is not { } extra || font.IsNull)
		{
			return;
		}

		_ = tk.AddDalamudAssetFont(Dalamud.DalamudAsset.NotoSansCjkRegular, new SafeFontConfig
		{
			SizePx = px,
			FontNo = extra.FontNo,
			GlyphRanges = extra.Ranges,
			MergeFont = font,
		});
	}

	public static ImFontPtr GetMonoFont(float scale)
	{
		if (!M3.IsInitialized || MathF.Abs(scale - 1f) < 0.005f)
		{
			return UiBuilder.MonoFont;
		}

		var key = FontKey(M3.PluginInterface.UiBuilder.FontDefaultSizePx * scale);

		return Resolve(_monoHandles, MonoFontCapacity, key, static px => M3.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(
			e => e.OnPreBuild(tk =>
			{
				var cfg = new SafeFontConfig { SizePx = px };
				tk.AddDalamudAssetFont(Dalamud.DalamudAsset.InconsolataRegular, cfg);
			})));
	}

	private static ImFontPtr Resolve(Dictionary<int, CachedFont> cache, int capacity, int key, Func<int, IFontHandle> create)
	{
		var frame = ImGui.GetFrameCount();
		if (!cache.TryGetValue(key, out var cached))
		{
			EvictIdle(cache, capacity - 1, frame);
			if (cache.Count >= capacity)
			{
				return Nearest(cache, key, frame) ?? ImGui.GetFont();
			}

			cached = new CachedFont(create(key));
			cache[key] = cached;
		}

		cached.LastUsedFrame = frame;
		if (cached.ResolvedFrame == frame)
		{
			return cached.Resolved;
		}

		var font = Loaded(cached.Handle) ?? Nearest(cache, key, frame);
		if (font is not { } found)
		{
			return ImGui.GetFont();
		}

		cached.Resolved = found;
		cached.ResolvedFrame = frame;
		return found;
	}

	private static ImFontPtr? Nearest(Dictionary<int, CachedFont> cache, int key, int frame)
	{
		CachedFont? nearest = null;
		var nearestKey = -1;
		ImFontPtr? fallback = null;
		foreach (var (other, candidate) in cache)
		{
			if (other == key || (fallback != null && Math.Abs(other - key) >= Math.Abs(nearestKey - key)))
			{
				continue;
			}

			if (Loaded(candidate.Handle) is { } ready)
			{
				nearest = candidate;
				nearestKey = other;
				fallback = ready;
			}
		}

		nearest?.LastUsedFrame = frame;

		return fallback;
	}

	private static ImFontPtr? Loaded(IFontHandle handle)
	{
		if (!handle.Available)
		{
			return null;
		}

		try
		{
			using var pushed = handle.Push();
			var font = ImGui.GetFont();
			return font.IsLoaded() ? font : null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	private static void EvictIdle(Dictionary<int, CachedFont> cache, int keep, int frame)
	{
		while (cache.Count > keep)
		{
			var oldestKey = -1;
			var oldestFrame = frame - IdleEvictionFrames;
			foreach (var (key, cached) in cache)
			{
				if (cached.LastUsedFrame < oldestFrame)
				{
					oldestKey = key;
					oldestFrame = cached.LastUsedFrame;
				}
			}

			if (oldestKey < 0)
			{
				return;
			}

			cache[oldestKey].Handle.Dispose();
			_ = cache.Remove(oldestKey);
		}
	}

	internal static void InvalidateDefaultFonts()
	{
		foreach (var cached in _defaultHandles.Values)
		{
			cached.Handle.Dispose();
		}

		_defaultHandles.Clear();

		foreach (var cached in _monoHandles.Values)
		{
			cached.Handle.Dispose();
		}

		_monoHandles.Clear();
	}

	internal static void ResetExtraGlyphs()
	{
		_extraGlyphs = null;
		_extraGlyphsKey = string.Empty;
	}

	public static void DisposeAll()
	{
		foreach (var cached in _handles.Values)
		{
			cached.Handle.Dispose();
		}

		_handles.Clear();

		InvalidateDefaultFonts();
	}
}
