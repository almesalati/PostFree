# Themes and density

PostFree uses the Fluent design (Windows 11 style) on every OS, with a light and a dark palette, two densities, and configurable interface and code fonts.

## Theme

| Theme | Behaviour |
| --- | --- |
| System | Follows the operating system's light or dark setting. The default. |
| Light | Always light. |
| Dark | Always dark. |

Change it from:

- View > Theme > System, Light or Dark (the current one is checked),
- the toolbar's settings button > Theme,
- Preferences > Themes, which shows a small preview of each,
- the command palette (type `theme`).

![The Themes page of Preferences, with previews of the System, Light and Dark themes and the density setting](../images/user-guide/preferences-themes.png)

The switch is immediate in every open window. The choice is saved in `settings.json` (`theme`).

Text colours in both palettes are chosen for at least 4.5:1 contrast (WCAG AA) on the window and card backgrounds, including the HTTP method badges.

![The PostFree main window in the dark theme](../images/user-guide/theme-dark.png)

### Accent colour

There is no accent setting in the app. The accent colour (primary buttons, selection, focus) comes from the operating system's accent colour where the OS provides one.

## Density

| Density | Rows and controls | Body text |
| --- | --- | --- |
| Compact (default) | About 28 px | 13 px |
| Comfortable | 32 to 40 px (the standard Fluent sizes, larger touch targets) | 14 px |

Density changes the height and padding of buttons, text boxes, combo boxes, list and tree rows, tabs, menu items and table cells, and the default interface text size. Change it from View > Density, the toolbar's settings button > Density, or Preferences > Themes > Density. It applies immediately and is saved in `settings.json` (`density`).

## Fonts

Fonts are set in Preferences > Fonts and editor. See [Preferences](preferences.md#font) for the full list of options.

| Setting | Applies to | Default |
| --- | --- | --- |
| Interface font | Menus, buttons, lists and dialogs | JetBrains Mono (bundled) |
| Interface font size | The same | Follows the density (13 or 14 px); 11 to 18 px |
| Editor font | Bodies, scripts, responses, the URL and key-value cells | JetBrains Mono (bundled) |
| Editor font size | The same | 13 px; 10 to 24 px |
| Ligatures | Both fonts | Off |

JetBrains Mono ships with the app in two families: **JetBrains Mono NL** (no ligatures) and **JetBrains Mono** (joins `=>`, `!=`, `<=` and similar into one glyph). With a font set to Default, the Ligatures switch picks between them: off uses JetBrains Mono NL, on uses JetBrains Mono. Picking either family by name in the picker uses that bundled family, even if the same family is also installed.

### Font picker

The picker lists `Default (JetBrains Mono)`, the two bundled families (marked `Bundled`), then every font installed on the system in alphabetical order. Type in **Find a font…** to filter by name; `Up`/`Down` move and `Enter` or a click picks. The editor font picker lists monospace fonts only. The installed fonts are scanned the first time the picker is used, not at startup.

If the chosen font isn't installed (for example a settings file copied from another machine), the picker shows `not installed` next to it and text falls back to the bundled JetBrains Mono, then to the OS interface font (Segoe UI on Windows, Inter on Linux, the system font on macOS).

### Editor options

Also under Preferences > Fonts and editor: **Indent with tabs**, **Indent size** and **Wrap lines** for every code editor. An editor's own Word wrap toggle overrides Wrap lines for that editor.

## Zoom

View > Zoom in (`Ctrl+=`), Zoom out (`Ctrl+-`) and Reset zoom (`Ctrl+0`) scale the whole window content in 10% steps between 70% and 200%. While the zoom isn't 100%, the status bar shows it; click it to reset.

## Layout

Two layout settings sit beside the theme:

- **Request beside response** (View menu, `Ctrl+Alt+L`, or Preferences > General): the response shows to the right of the request instead of below.
- **Reset layout** (View menu or the toolbar's settings button): puts the docked panels back in their default places.
