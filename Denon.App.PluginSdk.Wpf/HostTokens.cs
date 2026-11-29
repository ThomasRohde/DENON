namespace Denon.App.PluginSdk.Wpf;

// The host's theme and skin keys (Denon.App.Desktop/Themes). Keep in step with the host: a test checks both ways.

/// <summary>
/// Brush tokens for <see cref="HostTheme.Brush(string)"/> and <see cref="HostTheme.Bind"/> (the key without "Brush").
/// For a state use the aliases (<see cref="Success"/>, <see cref="Warning"/>, <see cref="Danger"/>, <see cref="Info"/>,
/// <see cref="Accent"/> and their <c>Text</c>, <c>Bg</c> and <c>Border</c> variants), not the hue families
/// (<c>AccentEmerald…</c>), so a host theme can recolor the state.
/// </summary>
public static class HostBrushes
{
    public const string Accent = "Accent";

    public const string AccentAmber = "AccentAmber";

    public const string AccentAmberBg = "AccentAmberBg";

    public const string AccentAmberBright = "AccentAmberBright";

    public const string AccentAmberDeep = "AccentAmberDeep";

    public const string AccentAmberSubtleBg = "AccentAmberSubtleBg";

    public const string AccentAmberSubtleBgDeep = "AccentAmberSubtleBgDeep";

    public const string AccentAmberText = "AccentAmberText";

    public const string AccentBg = "AccentBg";

    public const string AccentBgDeep = "AccentBgDeep";

    public const string AccentBlueBorder = "AccentBlueBorder";

    public const string AccentBlueBorderSoft = "AccentBlueBorderSoft";

    public const string AccentBlueSubtleBg = "AccentBlueSubtleBg";

    public const string AccentBlueText = "AccentBlueText";

    public const string AccentBlueTextSoft = "AccentBlueTextSoft";

    public const string AccentBorder = "AccentBorder";

    public const string AccentBorderStrong = "AccentBorderStrong";

    public const string AccentBright = "AccentBright";

    public const string AccentCrimson = "AccentCrimson";

    public const string AccentCrimsonBg = "AccentCrimsonBg";

    public const string AccentCrimsonBgDeep = "AccentCrimsonBgDeep";

    public const string AccentCrimsonBgStrong = "AccentCrimsonBgStrong";

    public const string AccentCrimsonBorder = "AccentCrimsonBorder";

    public const string AccentCrimsonBright = "AccentCrimsonBright";

    public const string AccentCrimsonDeep = "AccentCrimsonDeep";

    public const string AccentCrimsonText = "AccentCrimsonText";

    public const string AccentCyan = "AccentCyan";

    public const string AccentCyanBorder = "AccentCyanBorder";

    public const string AccentCyanBorderStrong = "AccentCyanBorderStrong";

    public const string AccentCyanBright = "AccentCyanBright";

    public const string AccentCyanDim = "AccentCyanDim";

    public const string AccentCyanGlow = "AccentCyanGlow";

    public const string AccentCyanInk = "AccentCyanInk";

    public const string AccentCyanSubtleBg = "AccentCyanSubtleBg";

    public const string AccentCyanSubtleBgDeep = "AccentCyanSubtleBgDeep";

    public const string AccentCyanText = "AccentCyanText";

    public const string AccentCyanVivid = "AccentCyanVivid";

    public const string AccentDeep = "AccentDeep";

    public const string AccentDim = "AccentDim";

    public const string AccentEmerald = "AccentEmerald";

    public const string AccentEmeraldBorder = "AccentEmeraldBorder";

    public const string AccentEmeraldBright = "AccentEmeraldBright";

    public const string AccentEmeraldDeep = "AccentEmeraldDeep";

    public const string AccentEmeraldDeeper = "AccentEmeraldDeeper";

    public const string AccentEmeraldSubtleBg = "AccentEmeraldSubtleBg";

    public const string AccentEmeraldSubtleBgDeep = "AccentEmeraldSubtleBgDeep";

    public const string AccentEmeraldText = "AccentEmeraldText";

    public const string AccentGlow = "AccentGlow";

    public const string AccentIndigo = "AccentIndigo";

    public const string AccentIndigoDeep = "AccentIndigoDeep";

    public const string AccentIndigoSubtleBg = "AccentIndigoSubtleBg";

    public const string AccentIndigoText = "AccentIndigoText";

    public const string AccentInk = "AccentInk";

    public const string AccentMid = "AccentMid";

    public const string AccentPink = "AccentPink";

    public const string AccentPinkSubtleBg = "AccentPinkSubtleBg";

    public const string AccentPinkText = "AccentPinkText";

    public const string AccentRoseText = "AccentRoseText";

    public const string AccentSky = "AccentSky";

    public const string AccentSkyDeep = "AccentSkyDeep";

    public const string AccentTeal = "AccentTeal";

    public const string AccentText = "AccentText";

    public const string AccentViolet = "AccentViolet";

    public const string AccentVioletBorder = "AccentVioletBorder";

    public const string AccentVioletSubtleBg = "AccentVioletSubtleBg";

    public const string AccentVioletText = "AccentVioletText";

    public const string AccentVivid = "AccentVivid";

    public const string BorderHairline = "BorderHairline";

    public const string BorderSpec = "BorderSpec";

    public const string CardBg = "CardBg";

    public const string CardElevated = "CardElevated";

    public const string ChassisBg = "ChassisBg";

    public const string ControlBg = "ControlBg";

    public const string ControlHover = "ControlHover";

    public const string Danger = "Danger";

    public const string DangerBg = "DangerBg";

    public const string DangerBgDeep = "DangerBgDeep";

    public const string DangerBgStrong = "DangerBgStrong";

    public const string DangerBorder = "DangerBorder";

    public const string DangerBright = "DangerBright";

    public const string DangerDeep = "DangerDeep";

    public const string DangerText = "DangerText";

    public const string Info = "Info";

    public const string InfoBg = "InfoBg";

    public const string InfoBgStrong = "InfoBgStrong";

    public const string InfoBorder = "InfoBorder";

    public const string InfoText = "InfoText";

    public const string InfoTextSoft = "InfoTextSoft";

    public const string Ink00 = "Ink00";

    public const string Ink01 = "Ink01";

    public const string Ink02 = "Ink02";

    public const string Ink03 = "Ink03";

    public const string Ink04 = "Ink04";

    public const string Ink05 = "Ink05";

    public const string Ink06 = "Ink06";

    public const string Ink07 = "Ink07";

    public const string Ink08 = "Ink08";

    public const string Ink09 = "Ink09";

    public const string Ink10 = "Ink10";

    public const string Ink11 = "Ink11";

    public const string Ink12 = "Ink12";

    public const string Ink13 = "Ink13";

    public const string Ink14 = "Ink14";

    public const string Ink15 = "Ink15";

    public const string Ink16 = "Ink16";

    public const string OledBg = "OledBg";

    public const string OverlayHighlightClear = "OverlayHighlightClear";

    public const string OverlayHighlightFaint = "OverlayHighlightFaint";

    public const string OverlayHighlightSoft = "OverlayHighlightSoft";

    public const string OverlayScrim = "OverlayScrim";

    public const string SidebarBg = "SidebarBg";

    public const string Success = "Success";

    public const string SuccessBg = "SuccessBg";

    public const string SuccessBgDeep = "SuccessBgDeep";

    public const string SuccessBgStrong = "SuccessBgStrong";

    public const string SuccessBorder = "SuccessBorder";

    public const string SuccessBright = "SuccessBright";

    public const string SuccessText = "SuccessText";

    public const string TextDisabled = "TextDisabled";

    public const string TextFaint = "TextFaint";

    public const string TextMuted = "TextMuted";

    public const string TextOnAccent = "TextOnAccent";

    public const string TextOnScrim = "TextOnScrim";

    public const string TextPrimary = "TextPrimary";

    public const string TextSecondary = "TextSecondary";

    public const string TextSoft = "TextSoft";

    public const string TextStrong = "TextStrong";

    public const string Warning = "Warning";

    public const string WarningBg = "WarningBg";

    public const string WarningBgDeep = "WarningBgDeep";

    public const string WarningBgStrong = "WarningBgStrong";

    public const string WarningBorder = "WarningBorder";

    public const string WarningBright = "WarningBright";

    public const string WarningDeep = "WarningDeep";

    public const string WarningText = "WarningText";
}

/// <summary>Control styles for <see cref="HostTheme.Style(string)"/> (the host's window chrome styles are left out).</summary>
public static class HostStyles
{
    public const string ChipButton = "ChipButton";

    public const string DangerButton = "DangerButton";

    public const string DarkExpanderStyle = "DarkExpanderStyle";

    public const string EqBarStyle = "EqBarStyle";

    public const string FocusRing = "FocusRing";

    public const string FocusRingRound = "FocusRingRound";

    public const string HardwareChipButton = "HardwareChipButton";

    public const string HeroOledCard = "HeroOledCard";

    public const string HeroPlayCircleButton = "HeroPlayCircleButton";

    public const string OledMonoText = "OledMonoText";

    public const string PrimaryButton = "PrimaryButton";

    public const string SecondaryButton = "SecondaryButton";

    public const string SectionLabelStyle = "SectionLabelStyle";

    public const string SuccessChipButton = "SuccessChipButton";

    public const string SurfaceCard = "SurfaceCard";

    public const string ToggleSwitchStyle = "ToggleSwitchStyle";

    public const string TransportCircleButton = "TransportCircleButton";

    public const string VolumeSliderStyle = "VolumeSliderStyle";
}

/// <summary>Skin typography keys (font families, font sizes, corner radii) for <see cref="HostSkin.Token"/>.</summary>
public static class HostTypography
{
    public const string DisplayFont = "DisplayFont";

    public const string UiFont = "UiFont";

    public const string MonoFont = "MonoFont";

    public const string FontSize00 = "FontSize00";

    public const string FontSize01 = "FontSize01";

    public const string FontSize02 = "FontSize02";

    public const string FontSize03 = "FontSize03";

    public const string FontSize04 = "FontSize04";

    public const string FontSize05 = "FontSize05";

    public const string FontSize06 = "FontSize06";

    public const string FontSize07 = "FontSize07";

    public const string FontSize08 = "FontSize08";

    public const string FontSize09 = "FontSize09";

    public const string FontSize10 = "FontSize10";

    public const string FontSize11 = "FontSize11";

    public const string FontSize12 = "FontSize12";

    public const string FontSize13 = "FontSize13";

    public const string FontSize14 = "FontSize14";

    public const string Radius00 = "Radius00";

    public const string Radius01 = "Radius01";

    public const string Radius02 = "Radius02";

    public const string Radius03 = "Radius03";

    public const string Radius04 = "Radius04";

    public const string Radius05 = "Radius05";

    public const string Radius06 = "Radius06";

    public const string Radius07 = "Radius07";

    public const string Radius08 = "Radius08";

    public const string Radius09 = "Radius09";
}
