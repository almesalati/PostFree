# Remote desktop

PostFree opens Remote Desktop (RDP) sessions to Windows computers and servers. On Windows the session runs in a tab, using the Remote Desktop client that comes with Windows. On macOS and Linux PostFree opens the installed Remote Desktop app with the target and its options.

## Connecting

**Tools > Remote desktop…** (`Ctrl+Alt+R`, or type `remote` in the [command palette](command-palette.md)) opens the quick-connect form:

| Field | Meaning |
| --- | --- |
| Recent | The last ten targets of this workspace. Picking one fills the form. |
| Host | A name or address. Add `:port` for a port other than 3389 (`server:3390`, `[fe80::1]:3390`). |
| User, Domain | The account to sign in with. The domain can be empty, or part of the user (`CORP\alice`, `alice@corp.example`). |
| Password | Used for this session only. Empty: the client asks when the session starts. |
| Save the password | Keeps it in the workspace's `.postfree/` folder, protected by the OS keyring (DPAPI on Windows, the Keychain on macOS, libsecret on Linux). It is never written to the workspace files or to a `.rdp` file, and never sent to a collaboration server. Clear the box to forget a saved password. |
| Display | **Fit to the tab** (the remote desktop takes the tab's size and follows it when the tab is resized), a fixed size (scaled to fit the tab), **Full screen**, or **Full screen, all monitors**. |
| Colours | 32, 24, 16 or 15 bits per pixel. |
| Sound | Play on this computer, leave it on the remote computer, or off. |
| Connection | Detect the link automatically, or tune for a LAN, broadband or a slow link (no wallpaper, themes or animations). |
| RD Gateway | A Remote Desktop Gateway to connect through. Empty: connect directly. |
| Share the clipboard, local drives, printers | What the remote computer can use from this one. |
| Network Level Authentication | Sign in before the session starts (CredSSP). Turn it off only for servers that don't support it. |
| Administrative (console) session | The server's console session, as `mstsc /admin`. |

Recent targets (without passwords) are kept per workspace in `.postfree/`, so they stay on this computer.

## From a saved host

A host in the [Remote hosts](remote-hosts.md) pane with remote desktop turned on (the host dialog's **Protocols > Enable remote desktop (RDP)**) gets **Remote desktop** at the top of its right-click menu; for a host with remote desktop only, double-click opens it. A Windows host without remote desktop offers **Enable remote desktop…**, which opens its editor with the section on.

| Setting (host dialog) | Meaning |
| --- | --- |
| RDP port, user, domain | Empty port is 3389; an empty user is the host's SSH user. |
| RDP password | Stored in `.postfree/`, protected by the OS keyring, never in the host file. Without one, opening the session asks for it, with **Remember the password**; leave it empty to let the remote computer ask. |
| Display, RD Gateway, clipboard, drives, console session | Saved in the host file (shared with the workspace), so teammates get the same session. Colours, sound, printers and connection tuning take their defaults; **Tools > Remote desktop…** sets them for a one-off session. |

A host behind jump hosts is reached through an SSH tunnel: PostFree forwards a free local port through the last jump host to the host's RDP port and connects the session to `127.0.0.1:<port>`. The tunnel shows in the pane's **Tunnels** list while it runs and stops when the session tab closes (on macOS and Linux, stop it there when you are done). Such sessions don't go into **Recent**. Address, user and gateway may hold `{{variables}}` of the active environment.

## The session tab (Windows)

The tab shows the remote desktop and a toolbar:

| Button | Does |
| --- | --- |
| **Ctrl+Alt+Del** | Sends Ctrl+Alt+Del to the remote computer (to lock it, change the password or start Task Manager). Inside the session, `Ctrl+Alt+End` does the same. |
| **Full screen** | The session takes the whole screen; the connection bar at the top brings it back to the tab, as does `Ctrl+Alt+Break`. |
| **Disconnect** | Ends the connection. The remote session keeps running, as when you close the Remote Desktop window. |
| **Reconnect** | Connects again with the same options. |

Click the session to type into it: while it has the keyboard, keys go to the remote computer, including the app's shortcuts. Click anywhere else in PostFree to get the keyboard back. Switching tabs or opening a dialog or the command palette keeps the session connected; the session is hidden while something of PostFree shows over it.

Certificate warnings and credential prompts are the Remote Desktop client's own. When a connection fails or ends, the tab says why (the client's explanation and its code) and offers **Reconnect**.

Sessions are not restored when PostFree restarts; reopen them from **Recent**.

## macOS and Linux

PostFree starts the installed client and the session runs in its window:

| System | Client |
| --- | --- |
| macOS | **Windows App** (formerly Microsoft Remote Desktop), from the App Store. PostFree opens a `.rdp` file of the target with it; the app asks for the password. |
| Linux | **FreeRDP** (`xfreerdp3` or `xfreerdp`). The password is passed on its standard input, never on the command line. Without FreeRDP, **Remmina** opens a `.rdp` file of the target and asks for the password. |

When none is installed PostFree says which one to install. The `.rdp` files are written to `.postfree/temp/rdp/` without the password, and removed on a later launch.
