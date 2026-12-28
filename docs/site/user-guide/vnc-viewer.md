# VNC viewer

PostFree has a built-in VNC client: the remote screen opens in a tab, on Windows, macOS and Linux alike, with nothing else to install. It shows virtual machine consoles (QEMU and Proxmox VE), Linux desktops served by TigerVNC, x11vnc or similar, and any other VNC (RFB) server.

## Connecting

**Tools > VNC viewer…** (`Ctrl+Alt+V`, or type `vnc` in the [command palette](command-palette.md)) asks for:

| Field | Meaning |
| --- | --- |
| Address | `host` (port 5900), `host:1` (display 1, port 5901: numbers below 100 are displays), `host:5905`, `host::42` (that exact port), `[fe80::1]:5901` for IPv6, or a `ws://` / `wss://` URL for a server behind a WebSocket proxy (websockify, noVNC setups). |
| Password | The VNC password. Leave it empty for a server without one. |

Nothing is saved: the password stays in memory for **Reconnect** until the tab closes. Opening the same address again selects its tab.

Other panes open consoles directly in a VNC tab, asking their API for a fresh one-time ticket every time the tab connects or reconnects.

## The console tab

- The screen fits the tab and keeps its aspect ratio. **Fit to the tab** (the toolbar toggle) off shows it at its actual size, one remote pixel per screen pixel, with scroll bars. When the remote machine changes its resolution the tab follows.
- Click the screen to give it the keyboard. While it has it, every key goes to the remote machine, `Tab`, arrows, function keys and shortcuts such as `Ctrl+W` included. `Ctrl+Tab` (switch tabs) and `Alt+F4` stay with PostFree; **Ctrl+Alt+Del** on the toolbar, or `Ctrl+Alt+End`, sends Ctrl+Alt+Del. Keys held when the screen loses the keyboard are released on the remote machine.
- On servers that support it (QEMU, so Proxmox consoles) keys are sent as the physical key pressed, so the guest's keyboard layout decides the character, whatever your layout is. Other servers get the character your layout produces.
- Mouse buttons, the wheel (vertical and horizontal) and dragging work as on a local screen; the remote pointer shape is drawn as the local pointer, so it never lags.
- **Share the clipboard** (off by default): text copied on the remote machine goes to your clipboard, and text you copied goes to the remote clipboard when the screen gets the keyboard. VNC carries Latin-1 text only: other characters arrive as `?`.
- **Screenshot**: copy the screen to the clipboard or save it as a PNG.
- **Reconnect** closes the connection and opens a new one.

A connection that dies silently (a cable, a VPN) is noticed within about 30 seconds. While the tab connects, after a refused password, or when the connection drops, a card over the last picture says so, with **Reconnect**. Closing the tab closes the connection.

## Security and encodings

PostFree speaks RFB 3.3 to 3.8 with no authentication, VNC password authentication, and VeNCrypt with X.509 certificates (TLS) with or without a VNC password. A server certificate that doesn't validate is refused unless the pane that opened the console trusts it. A plain TCP connection is not encrypted (VNC password authentication only protects the password): reach servers outside your network through a VPN, an SSH tunnel or a `wss://` proxy.

Screen updates use ZRLE, Hextile, CopyRect or Raw, whichever the server prefers of these; Tight is not supported. Anonymous-TLS and user-name VeNCrypt variants are not supported either.
