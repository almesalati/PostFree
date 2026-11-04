# Terminal

**Tools > New terminal** (Ctrl+Shift+\`) opens a terminal tab running your shell in the workspace folder. Open as many as you like; each tab has its own shell. The terminal is xterm-compatible, so full-screen programs (vim, htop, less, tmux, mc) work as they do in other terminals.

## Shells

PostFree looks for the shells installed on your computer:

| Windows | macOS and Linux |
|---|---|
| PowerShell 7, Windows PowerShell, Command Prompt, Git Bash, and each WSL distribution | your login shell (`$SHELL`), bash, zsh, fish |

**Tools > New terminal with** lists them. Picking one opens a terminal with it and makes it the default for **New terminal**. The command palette (Ctrl+Shift+P, type `terminal`) has the same entries. On macOS, shells start as login shells, as Terminal.app does.

To add a shell PostFree doesn't find, add it to `Terminal.Profiles` in the app's `settings.json`, for example:

```json
"Terminal": {
  "DefaultProfile": "Nushell",
  "Profiles": [ { "Name": "Nushell", "Command": "C:\\Tools\\nu.exe", "Args": [] } ],
  "Scrollback": 10000
}
```

`Scrollback` is how many lines each terminal keeps above the screen.

## Working in the terminal

- **Typing** goes to the shell, including Ctrl+letter keys (Ctrl+C, Ctrl+R, Ctrl+W, Ctrl+L), Alt+key (sent as Meta, for readline and Emacs) and the function keys. App shortcuts that use Ctrl+Shift (the command palette, New terminal), Ctrl+1…9, Ctrl+Tab and Ctrl+PageUp / PageDown keep working.
- **Select** by dragging; double-click selects a word, triple-click a line, Shift+click extends the selection. When a program uses the mouse (htop, vim with `mouse=a`), hold Shift to select anyway.
- **Copy** with Ctrl+Shift+C or Ctrl+Insert, or Ctrl+C while text is selected (otherwise Ctrl+C interrupts the program). **Paste** with Ctrl+Shift+V or Shift+Insert, and Ctrl+V on Windows. Programs that ask for bracketed paste get the pasted text marked as such, so a multi-line paste isn't run line by line. On macOS these are Cmd+C and Cmd+V.
- **Scroll** the history with the wheel, the scroll bar or Shift+PageUp / PageDown. Typing brings you back to the bottom. In a full-screen program the wheel moves its cursor instead.
- **Find** (Ctrl+Shift+F) searches the screen and the history, newest first: Enter and Shift+Enter go to the next and previous match, Esc closes the bar.
- **Links**: web addresses in the output, and the links programs print with OSC 8, are underlined when you point at them. Ctrl+Click (Cmd+Click on macOS) opens them in the browser. Only web and mail links open.
- **Text size**: Ctrl+wheel, Ctrl+= and Ctrl+- (Ctrl+0 resets). It applies to every terminal and is kept. The font is the code font from Preferences.
- **Right-click** for Copy, Paste, Select all, Find, Clear history and Restart.

The tab title is what the program sets (most shells show the current folder or command), else the shell's name.

## When the shell exits

The tab stays open with its output and shows the exit code. **Restart** starts the shell again in the same tab. Closing the tab ends the shell and the programs it started. Terminal tabs are not reopened with the workspace.

## Colours

The 16 standard colours, the text and background, the cursor and the selection follow the light and dark themes. Programs can also use the 256-colour palette and 24-bit colour. Asked for the terminal's background colour (as vim does to pick a light or dark scheme), PostFree answers with the theme's.

## Limits

- Lines aren't re-wrapped when the window gets narrower or wider: long lines are cut at the edge, as in xterm.
- Character widths come from a built-in table. A rare symbol may take one cell where another terminal takes two.
- Input methods (IME) show no composition window in the terminal yet.
