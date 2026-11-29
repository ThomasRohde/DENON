# Theming and skins (2.0.0)

Status: built. Themes: Dark, Light and Follow Windows. Skins: Default, Hi-Fi, Compact and Large. Both switch
live from Settings → Appearance, and any skin works with any theme.

## Two layers

| Layer | What it changes | Files | Switch |
|---|---|---|---|
| **Theme** (palette) | Colors only: the neutral ramp, text levels, accent families, overlays | `Themes/Palettes/<Id>.xaml` | Live |
| **Skin** | The rest of the look, as tokens: fonts, type scale, corner radii, spacing and size scales, meter materials | `Themes/Skins/<Id>.xaml` and `MeterPalette.<Id>` | Live |

A theme never changes shapes or sizes; a skin never sets a UI color. A skin draws with the theme's tokens, so
every skin works with every theme. The meters are the one exception: their dial faces, printed ink and LEDs are
physical materials (`Controls/MeterPalette.cs`: dial faces, printed ink, needles, the LED screen), so they belong
to the skin. Each skin has two sets, like two models of a real meter: dark faces for dark themes, and light faces
for light themes (cream dials with black print and needles, a light LED screen with darker segments). The theme
picks the set (`SkinInfo.MetersFor`). Labels around the meters (the panel, the source pill) sit on the themed
panel and take theme colors.

Control templates and page layouts are the same in every skin (decision 1 below): `Themes/Styles.xaml` and
`Themes/Icons.xaml` are shared. The menus have full templates there (`ContextMenu`, `MenuItem` in all four roles,
separators, submenus, the disabled state), so none falls back to the light Windows menu; `MenuTemplateTests` builds
one in every theme and skin. The empty-state card of the YouTube, Stations and Cast pages is `EmptyStateCard`.

## Resource stack

`App.xaml` merges the layers in a fixed order. `ThemeManager` replaces a layer in its slot; the order is the
contract:

| Slot | Dictionary | Owner |
|---|---|---|
| 0 | `Themes/Palettes/Dark.xaml` (or another palette) | theme |
| 1 | `Themes/Brushes.xaml`: a brush per color token, role aliases, gradients | theme (rebuilt with the palette) |
| 2 | `Themes/Skins/Default.xaml` (or another skin): fonts, type scale, radius scale, `SpaceScale`, `SizeScale` | skin |
| 3 | `Themes/Icons.xaml`: vector icons | shared |
| 4 | `Themes/Styles.xaml`: control styles and templates | shared |

The application resources also hold `SkinMetrics` (the current spacing and size scales, see below), so plugins
can bind to it by name.

## How a live theme switch reaches every pixel

1. `ThemeManager.ApplyTheme` puts the new palette in slot 0 and a fresh `Brushes.xaml` in slot 1. The brushes are
   frozen; a switch makes new brushes instead of changing old ones.
2. XAML refers to color tokens with `{DynamicResource …Brush}` (never `StaticResource`), so every element follows
   the new dictionaries. A guard test fails on a `StaticResource` color reference.
3. `ThemeManager` then walks the open windows (visual and logical tree) and
   - reads again every binding that gives an element a brush or color, local or from a template: view models and
     converters build brushes from token names when they are read, so they return the new theme's brush. View
     models keep a token name, never a brush instance;
   - gives an element that holds an old theme brush as a plain value (code that assigned `Foreground = …`, for
     example the Chromecast and Apple TV pages, which are built in code) a live reference to the same token.

   It walks the views registered with `ThemeManager.TrackDetachedRoot` too: a plugin page the app keeps while
   another page shows is in no window then. Text and password boxes get the app's `TextBoxContextMenu`, because
   WPF's own menu for them is a private ContextMenu subclass that the menu styles never reach.
4. `ThemeManager` sets `MeterPalette.Current` to the skin's set for the new theme. Code that draws with theme
   colors or meter materials listens to `ThemeManager.ThemeChanged` (tray menu, VU dials, LED spectrum).
5. Plugins use the SDK's WPF helpers (`Denon.App.PluginSdk.Wpf`): built-in plugins use the same XAML rules;
   code-built pages read `HostTheme.Brush(…)` at each use (never cache a brush in a static field) or bind with
   `HostTheme.Bind` (`SetResourceReference`).

## How a live skin switch reaches every pixel

1. `ThemeManager.ApplySkin` puts the skin's dictionary in slot 2, sets `MeterPalette.Current` to the skin's meter
   materials for the current theme, updates `SkinMetrics` and raises `ThemeManager.SkinChanged`.
2. XAML refers to the skin tokens with `DynamicResource`: `FontSizeNN`, `RadiusNN`, `DisplayFont`, `UiFont`,
   `MonoFont` and the `Icon*` geometries. A guard test fails on a `StaticResource` reference to them.
3. Spacing and sizes are written in Default-skin pixels with two markup extensions
   (`Infrastructure/Theming/SkinMetrics.cs`):
   - `Margin="{skin:Space 0,0,0,12}"`, `Padding="{skin:Space 12,8}"`: one, two or four values, like a `Thickness`;
   - `Width="{skin:Size 32}"`, also for column and row definitions.
   Each is a binding to `SkinMetrics.Current`, which multiplies the value by the skin's `SpaceScale` or `SizeScale`
   (rounded to half pixels; the Default scale 1 keeps the value exact). A guard test fails on a literal non-zero
   margin or padding, or a literal size above 2 px (thinner sizes are hairlines and stay fixed). Window sizes,
   border thicknesses and stroke widths stay fixed.
4. The VU dials and the LED spectrum listen to `SkinChanged` and redraw with the new fonts and materials.
5. Plugins use `HostSkin` from the SDK's WPF helpers (`Denon.App.PluginSdk.Wpf`):
   - built-in plugins (XAML) use its `{skin:Space}` and `{skin:Size}`, which bind to the host's `SkinMetrics`
     resource by name, and `DynamicResource` for type, radii and fonts;
   - pages built in code (Chromecast, Apple TV) call `HostSkin.Follow(root)` on each element tree they build: it
     turns the literal margins, padding and sizes into live skin bindings. Font sizes and radii use
     `element.Token(property, "FontSize10")` (`SetResourceReference`).

## Checking without a screen

Screenshot mode: `--capture-screenshots <dir>` with `--theme <id>`, `--skin <id>`, `--switch-theme <id>` and
`--switch-skin <id>` (start with Dark and Default, then switch live with the window open) and `--all-pages`
(every page and plugin page, plus `15-insights.png` with made-up events and `16-appearance.png` with the Hi-Fi skin).
A start in a theme or skin and a live switch to it give the same pixels; only the clock and the animated
"now playing" bars differ. `--fit` sizes the window as a first start does (and writes `fit.txt`), and
`--capture-splash` adds the splash screen as `00-splash.png`, and `--capture-dialog` the app's own dialog (`AppDialog`,
used for every question and notice in place of the Windows message box) as `00-dialog.png`.

The website and README pictures come from screenshot mode, never from your own app (it uses an empty temporary data
folder, a demo receiver and the built-in plugins in demo mode):

- Website, `site/public/shots/dark` and `light`: `--all-pages --fit --capture-splash`, and the same with
  `--theme light`. Save each PNG as WebP (quality about 88) under the same name. Update the size in
  `site/src/components/Shot.astro` when the fitted height changes.
- Skins, `site/public/shots/skins`: `--skin hifi --fit`, `--skin hifi --theme light --fit`,
  `--skin compact --theme light --fit` and `--skin large --fit`; take `01-control-deck.png`. The sizes are in
  `site/src/pages/index.astro`.
- README, `docs/screenshots` (1360 × 920): `--all-pages` without `--fit`; `01` to `06` keep their names,
  `15-insights.png` becomes `07-insights.png` and `16-appearance.png` becomes `08-appearance.png`.

The fitted size depends on the monitor. Look at every picture before you commit it.

## Window size and skins

The main window fits the skin (`Infrastructure/WindowFitter.cs`): at the skin's width (1360 DIPs × `SizeScale`) it
finds the smallest height at which no scroll area of the Control Deck scrolls, limited to the monitor's work area,
and centers the window. It measures before the window shows (after the deck's bindings attach), so the first
frame has the final size. On the first start with the Default skin it picks Compact when Default would scroll,
and Large when the work area is at least 2200 × 1400 DIPs and Large fits. `WindowAutoFit` grows the window when the
deck grows until the user moves or resizes it; a skin switch refits it. The placement is saved in
`Ui.Window` with `SaveUiStateAsync`, which also saves the splash marker, theme and skin. It does not raise
`SettingsChanged` (no editor reload, no HEOS reconnect), and while the settings file is being recovered it keeps the
change in memory until the user's next explicit save. On a screen smaller than the window's own minimum
(960 × 580 DIPs, for example 1366 × 768 at 150 %) the minimum shrinks to the work area.

## Palette contract

- Every palette defines exactly the keys of `Dark.xaml` (test: `ThemePaletteTests`).
- `Ink00` is the window background; higher `Ink` steps stand out more from it (cards, controls), and the steps from
  `Ink09` up are lines and borders. A light palette runs from light to dark.
- Text levels keep a minimum contrast on every surface (`Ink01`–`Ink08`) in every palette (test): primary and
  strong 7:1, soft, secondary and muted 4.5:1, faint 3:1.
- `Accent*Text` colors are for text on the page; `Accent*SubtleBg` and `*Border` for tinted chips and panels.
  A light palette makes the text colors darker and the subtle backgrounds lighter.
- `Overlay*` colors are highlights and scrims with alpha. `OverlayHighlight*` is white on dark palettes and may
  be dark on light ones.

## State aliases

Views and code color a state through an alias, never through the hue family behind it, so a theme can recolor a
state (for example a color-blind theme) without touching the hues or the views:

| Alias | For | Hue in Dark and Light |
|---|---|---|
| `Success` | on, connected, passed, saved | emerald |
| `Warning` | needs attention, standby, unsaved changes | amber |
| `Danger` | errors, failed, offline, destructive actions | crimson |
| `Info` | neutral news, running checks, info badges | cyan (the color), blue (text and badge border) |
| `Accent` | selection, focus, primary buttons, links | cyan and sky |

Each has the variants the app, the browser pages and the built-in plugins use: every state has `X`, `XText`, `XBg`
and `XBorder`; some add `XBright`, `XDeep` (Warning, Danger, Accent), `XBgDeep`, `XBgStrong` (Success, Warning,
Danger, Info), `XTextSoft` (Info), and the accent `AccentVivid`, `AccentMid`, `AccentDim`, `AccentBorderStrong`,
`AccentGlow` and `AccentInk` (text on an accent fill).

- Every palette defines every alias as a color: `<Color x:Key="SuccessColor">#10B981</Color> <!-- AccentEmerald -->`.
  The comment names the hue the alias stands for, and a test keeps the alias at that hue's color, so editing a hue
  moves its states along. To recolor a state, give the alias another color and drop or change the comment.
  (A `StaticResource` alias does not work: in a compiled palette it reads back as null.)
- `Brushes.xaml` has a brush per alias (`SuccessBrush` …) and builds `AccentGradient` and `VolumeTrackGradient`
  from the aliases. Code asks for the token: `ThemeResources.Brush("Success")`.
- A skin sets no colors, so every theme and skin pair gives every alias the theme's color.
- The browser pages (Insights, the automation editor) get every palette color from `/theme.css` as a CSS variable
  (`ThemeCss`): an alias is `--success`, `--warning-text`, `--danger-bg`, `--info-bg-strong`, `--accent` …, a hue
  `--accent-emerald`. A test fails when a page names a state variable that `/theme.css` does not have.
- A hue that is not a state stays on its hue key: YouTube's red badges, the receiver-display amber of the sound
  mode and codec badges, the spectrum's source colors, the Insights chart series, the editor's trigger and action
  block colors, the Hue page's lamp-light amber, the Home Assistant page's emerald. The test `ThemeAliasTests` fails
  on any other use of a hue that has an alias: in the app's XAML and code (`NotStates`), in the built-in plugins
  (`PluginNotStates`) and in the browser pages' CSS, JS and HTML (`PageNotStates`). A new use that is not a state goes
  in that list with a reason, and an entry must match the uses that are left.
- Plugins get the alias names in `HostBrushes` (Plugin SDK 2.5). The external plugins (Apple TV, Chromecast, HomePod)
  still use the hues; they move with their next release.

## Skin contract

- Every skin defines exactly the keys of `Skins/Default.xaml` (test: `SkinTests`).
- The type scale rises from `FontSize00` to `FontSize14`, and `FontSize00` is at least 8.5 px.
- `SpaceScale` and `SizeScale` are between 0.5 and 2. Compact is not larger than Default, and Large is not smaller.
- A skin sets no colors. Its meter materials are two `MeterPalette` sets in code, one for dark themes and one for
  light themes (`MeterPalette.Default` and `DefaultLight`, `HiFi` and `HiFiLight`), registered with the skin in
  `ThemeManager.Skins`. Dark sets have dark faces and LED screens, light sets light ones; the print keeps its
  contrast on its face: ink 7:1, channel accents and red-zone numbers 4.5:1, source tags and LED labels 3:1
  (test: `MeterPaletteTests`).
- A bundled font is an embedded resource in `Themes/Fonts/` with its license file, and is listed in
  `THIRD-PARTY-NOTICES.md` (the installer copies it).

To add a skin: copy `Skins/Default.xaml`, change the values, register it in `ThemeManager.Skins` (id, name,
hint, file, dark and light meter palettes), and capture all pages with `--skin <id> --all-pages` in Dark and Light.

## Skins

| Skin | Type and spacing | Corners | Fonts | Meters |
|---|---|---|---|---|
| `default` | Default scale | Rounded | Segoe UI Variable, Cascadia Mono | Dark: dark faces, amber and cyan channels, cyan-to-red LEDs. Light: cream faces, black print, deep blue-to-red LEDs on a light screen |
| `hifi` (Hi-Fi) | Default scale | Nearly square | Bahnschrift (Windows), Share Tech Mono for numbers (bundled, OFL) | Dark: amber-backlit dials, teal fluorescent-display LEDs. Light: ivory dials with an amber lamp, deep teal LEDs on a pale LCD-style screen |
| `compact` | Type about 0.9×, spacing 0.75×, sizes 0.88× | Smaller | Default | Default |
| `large` (living room) | Type about 1.2×, spacing 1.25×, sizes 1.2× | Larger | Default | Default |

## Settings

`AppSettings.Ui.Theme`: `system` (follow the Windows app mode, default), `dark`, `light`.
`AppSettings.Ui.Skin`: `default`, `hifi`, `compact`, `large`. An unknown value gives Default.

## Skin decisions (2026-11-23)

1. **Scope: tokens only.** A skin sets fonts, type scale, corner radii, spacing and sizes, and meter materials.
   It does not change control templates or page layouts.
2. **Spacing is a skin token.** Compact and Large change the room, not only the text size. It is built as two
   scales (`SpaceScale`, `SizeScale`) over the Default pixels in the views, not as a fixed step table: the views
   use 34 different spacing values and many sizes, and scales keep the Default skin pixel-exact.
3. **Live switch**, like a theme.
4. **Built-in skins only.** No plugin skins, no user skin files.
5. **Any skin with any theme.** Skin and theme are two choices in Settings → Appearance.
6. **All plugin pages follow the skin**, with no Plugin SDK change (`HostSkin`).
7. **Fonts:** a skin may bundle an open font (SIL Open Font License), listed in the third-party notices.
8. **Light meters (2026-11-24).** In light themes the VU dials have cream faces and the spectrum a light screen
   (both a second material set per skin), so the meters do not sit as dark blocks on a light page.

## Not in scope now (noted for later)

- User theme files. If wanted: JSON with color tokens only, validated against the palette contract on import.
  No loose XAML from users: `XamlReader` can create any type, so it can run code.
- The tray menu (Windows Forms) keeps the Windows font and spacing in every skin.
