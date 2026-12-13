using System;

namespace LanRemote.Services;

/// <summary>
/// 基于端到端编码、TLS 传输与解码渲染实测吞吐设计的画质与帧率双向联动策略。
/// 1080p（Q92）支持最高 120 FPS；2K（Q92）支持最高 90 FPS；4K（Q90）在原生 4K 屏下限定最高 30 FPS。
/// 若已知被控端原生显示器低于所选上限，按实际输出有效像素自动放开帧率上限，避免无谓降帧。
/// </summary>
internal static class VideoProfilePolicy
{
	internal readonly record struct QualityTier(
		string Tag,
		string Label,
		int MaxWidth,
		int MaxHeight,
		int Quality,
		int MaxFps);

	internal readonly record struct LinkageResolution(
		string QualityTag,
		int MaxWidth,
		int MaxHeight,
		int Quality,
		int TargetFps,
		int EffectiveMaxFps,
		bool QualityAdjusted,
		bool FpsAdjusted,
		string? LinkageNotice);

	public static readonly QualityTier Tier1080p = new QualityTier("1920,1080,92", "1080p", 1920, 1080, 92, 120);
	public static readonly QualityTier Tier2K = new QualityTier("2560,1440,92", "2K", 2560, 1440, 92, 90);
	public static readonly QualityTier Tier4K = new QualityTier("3840,2160,90", "4K", 3840, 2160, 90, 30);

	private static readonly QualityTier[] AllTiers = { Tier1080p, Tier2K, Tier4K };

	public static QualityTier ParseQualityTier(string? tag)
	{
		if (!string.IsNullOrWhiteSpace(tag))
		{
			string normalized = tag.Trim();
			foreach (QualityTier tier in AllTiers)
			{
				if (tier.Tag.Equals(normalized, StringComparison.OrdinalIgnoreCase))
				{
					return tier;
				}
			}

			string[] parts = normalized.Split(',');
			if (parts.Length >= 2 && int.TryParse(parts[0], out int w))
			{
				if (w >= 3200)
				{
					return Tier4K;
				}
				if (w >= 2200)
				{
					return Tier2K;
				}
			}
		}
		return Tier1080p;
	}

	public static int ClampSupportedFps(int fps)
	{
		return fps switch
		{
			<= 45 => 30,
			<= 75 => 60,
			<= 105 => 90,
			_ => 120
		};
	}

	/// <summary>
	/// 结合被控端原屏尺寸，计算当前画质档位实际输出的最高安全帧率上限。
	/// 例如对方原生显示器为 1920×1080 时，选 2K/4K 实际仅按 1080p 输出，因此允许保持 120 FPS。
	/// </summary>
	public static int GetEffectiveMaxFps(QualityTier tier, int sourceScreenWidth = 0, int sourceScreenHeight = 0)
	{
		if (sourceScreenWidth <= 0 || sourceScreenHeight <= 0)
		{
			return tier.MaxFps;
		}

		int effectiveW = Math.Min(tier.MaxWidth, sourceScreenWidth);
		int effectiveH = Math.Min(tier.MaxHeight, sourceScreenHeight);
		if (effectiveW <= 1920 && effectiveH <= 1080)
		{
			return Tier1080p.MaxFps;
		}
		if (effectiveW <= 2560 && effectiveH <= 1440)
		{
			return Tier2K.MaxFps;
		}
		return Tier4K.MaxFps;
	}

	/// <summary>
	/// 当用户切换画质档位时，若当前帧率超出实际输出像素上限，自动联动降低帧率至最高安全值。
	/// </summary>
	public static LinkageResolution ResolveOnQualityChanged(
		string? selectedQualityTag,
		int currentFps,
		int sourceScreenWidth = 0,
		int sourceScreenHeight = 0)
	{
		QualityTier tier = ParseQualityTier(selectedQualityTag);
		int effectiveMaxFps = GetEffectiveMaxFps(tier, sourceScreenWidth, sourceScreenHeight);
		int normalizedFps = ClampSupportedFps(currentFps);
		if (normalizedFps <= effectiveMaxFps)
		{
			string? screenCapHint = GetScreenCapHintNotice(tier, sourceScreenWidth, sourceScreenHeight, normalizedFps);
			return new LinkageResolution(tier.Tag, tier.MaxWidth, tier.MaxHeight, tier.Quality, normalizedFps, effectiveMaxFps, QualityAdjusted: false, FpsAdjusted: false, LinkageNotice: screenCapHint);
		}

		int resolvedFps = effectiveMaxFps;
		string notice = $"已切至 {tier.Label}（实测高稳上限 {resolvedFps} 帧），帧率已自动联动为 {resolvedFps} FPS";
		return new LinkageResolution(tier.Tag, tier.MaxWidth, tier.MaxHeight, tier.Quality, resolvedFps, effectiveMaxFps, QualityAdjusted: false, FpsAdjusted: true, LinkageNotice: notice);
	}

	/// <summary>
	/// 当用户切换目标帧率时，若当前画质实际输出像素无法承载该帧率，自动联动下调画质至能承载的最高档位。
	/// </summary>
	public static LinkageResolution ResolveOnFpsChanged(
		string? currentQualityTag,
		int requestedFps,
		int sourceScreenWidth = 0,
		int sourceScreenHeight = 0)
	{
		QualityTier current = ParseQualityTier(currentQualityTag);
		int effectiveMaxFps = GetEffectiveMaxFps(current, sourceScreenWidth, sourceScreenHeight);
		int targetFps = ClampSupportedFps(requestedFps);
		if (targetFps <= effectiveMaxFps)
		{
			return new LinkageResolution(current.Tag, current.MaxWidth, current.MaxHeight, current.Quality, targetFps, effectiveMaxFps, QualityAdjusted: false, FpsAdjusted: false, LinkageNotice: null);
		}

		QualityTier bestCompatible = SelectHighestQualityForFps(targetFps, sourceScreenWidth, sourceScreenHeight);
		int bestMaxFps = GetEffectiveMaxFps(bestCompatible, sourceScreenWidth, sourceScreenHeight);
		string notice = $"{targetFps} 帧超出 {current.Label} 实测传输上限，画质已自动联动切至 {bestCompatible.Label}";
		return new LinkageResolution(bestCompatible.Tag, bestCompatible.MaxWidth, bestCompatible.MaxHeight, bestCompatible.Quality, targetFps, bestMaxFps, QualityAdjusted: true, FpsAdjusted: false, LinkageNotice: notice);
	}

	/// <summary>
	/// 给定目标帧率与被控端原屏尺寸，返回能够稳定承载该帧率的最高画质档位。
	/// </summary>
	public static QualityTier SelectHighestQualityForFps(int targetFps, int sourceScreenWidth = 0, int sourceScreenHeight = 0)
	{
		int fps = ClampSupportedFps(targetFps);
		for (int i = AllTiers.Length - 1; i >= 0; i--)
		{
			if (GetEffectiveMaxFps(AllTiers[i], sourceScreenWidth, sourceScreenHeight) >= fps)
			{
				return AllTiers[i];
			}
		}
		return Tier1080p;
	}

	/// <summary>
	/// 为画质下拉项生成右侧辅助提示（仅作用于下拉列表辅助列，不会污染收起后顶栏按钮显示）。
	/// </summary>
	public static string? FormatQualityHint(string? itemTag, int currentFps, int sourceScreenWidth = 0, int sourceScreenHeight = 0)
	{
		QualityTier tier = ParseQualityTier(itemTag);
		int effectiveMaxFps = GetEffectiveMaxFps(tier, sourceScreenWidth, sourceScreenHeight);
		int fps = ClampSupportedFps(currentFps);
		if (fps > effectiveMaxFps)
		{
			return $"降{effectiveMaxFps}帧";
		}

		if (sourceScreenWidth > 0 && sourceScreenHeight > 0 &&
			(tier.MaxWidth > sourceScreenWidth || tier.MaxHeight > sourceScreenHeight))
		{
			return $"原屏{FormatScreenBadge(sourceScreenWidth, sourceScreenHeight)}";
		}
		return null;
	}

	/// <summary>
	/// 为帧率下拉项生成右侧辅助提示（仅作用于下拉列表辅助列）。
	/// </summary>
	public static string? FormatFpsHint(int itemFps, string? currentQualityTag, int sourceScreenWidth = 0, int sourceScreenHeight = 0)
	{
		QualityTier current = ParseQualityTier(currentQualityTag);
		int effectiveMaxFps = GetEffectiveMaxFps(current, sourceScreenWidth, sourceScreenHeight);
		int fps = ClampSupportedFps(itemFps);
		if (fps <= effectiveMaxFps)
		{
			return null;
		}
		QualityTier targetTier = SelectHighestQualityForFps(fps, sourceScreenWidth, sourceScreenHeight);
		return $"切{targetTier.Label}";
	}

	private static string? GetScreenCapHintNotice(QualityTier tier, int sourceScreenWidth, int sourceScreenHeight, int activeFps)
	{
		if (sourceScreenWidth > 0 && sourceScreenHeight > 0 &&
			(tier.MaxWidth > sourceScreenWidth || tier.MaxHeight > sourceScreenHeight))
		{
			return $"对方显示器原生 {sourceScreenWidth}×{sourceScreenHeight}，已按原屏清晰度保持 {activeFps} FPS";
		}
		return null;
	}

	private static string FormatScreenBadge(int width, int height)
	{
		if (width <= 1920 && height <= 1080)
		{
			return "1080p";
		}
		if (width <= 2560 && height <= 1440)
		{
			return "2K";
		}
		return $"{width}p";
	}

	// 保留兼容旧测试签名的文字拼接辅助
	public static string FormatQualityOptionText(string? itemTag, int currentFps)
	{
		QualityTier tier = ParseQualityTier(itemTag);
		string? hint = FormatQualityHint(itemTag, currentFps);
		return hint == null ? tier.Label : $"{tier.Label} · {hint}";
	}

	public static string FormatFpsOptionText(int itemFps, string? currentQualityTag)
	{
		int fps = ClampSupportedFps(itemFps);
		string? hint = FormatFpsHint(fps, currentQualityTag);
		return hint == null ? $"{fps}帧" : $"{fps}帧 · {hint}";
	}
}
