# SSH terminal, files and commands

What you can do on a host of the [Remote hosts](remote-hosts.md) pane: open a shell, browse and edit its files over SFTP, and run saved commands on one host or many at once. All of it uses the host's settings (user, sign-in, jump hosts) and the active environment's variables.

## Terminal

Right-click a host and pick **Open terminal**, or double-click it. The tab is a [terminal](terminal.md) titled with the host's name, running your login shell on the server (`xterm-256color`, at the tab's size; resizing the tab resizes the remote terminal).

- Several terminals on one host share its connection: one sign-in, one jump-host hop.
- Select several hosts (Ctrl+click, Shift+click, or a folder) and pick **Open terminals** for one tab each.
- When the shell exits the tab shows its exit code. When the connection drops it says so ("The connection to web1 was lost: …"). **Restart** connects again with the host as it is now, so an edited host, a new password or another environment apply.

## Files (SFTP)

Right-click a host and pick **Files (SFTP)**. The tab opens in your home folder.

- **Path bar**: click a folder of the breadcrumb to go there; click the empty part of the bar (or press `Ctrl+L`) to type or paste a path and press `Enter`. A path can be absolute, start with `~` (your home folder) or be relative to the folder you are in (`logs`, `../conf`). A file's path opens its folder with the file selected, and opens the file in the editor. A long path keeps the current folder in view.
- **Back** (`Alt+Left`), **Forward** (`Alt+Right`), **Up** (`Backspace` or `Alt+Up`), **Home** and **Refresh** (`F5`) are beside it; the mouse's back and forward buttons work too. Going up or back selects the folder you came from, so the arrow keys carry on from there.
- **Bookmarks**: the star button, or `Ctrl+D`, bookmarks the folder you are in (the star fills); press it again to remove the bookmark. Its menu lists the host's bookmarks and the folders opened recently in this tab. Bookmarks are kept on this computer, per host.
- **Folder tree** on the left: expand folders with the chevron, click one to open it.
- **File list**: name, size, modified time, permissions (`-rw-r--r--`) and owner (the numeric user and group id). Click a column header to sort by it, again to reverse; an arrow marks the sorted column, folders stay first, and names with numbers sort by value (`file2` before `file10`). **Filter** (`Ctrl+F`, or just start typing in the list) narrows the list by name; `Esc` clears it. The eye button (`Ctrl+H`) shows dot files.
- **Ctrl+click** and **Shift+click** select several files (`Ctrl+A` selects all). The status line shows how many items the folder has and, on the right, how many are selected and their total size. The selection stays across a refresh or a new sort.
- Right-click files for **Edit**, **Download…**, **Rename…** (`F2`), **Move to…** (`F6`; type a folder, absolute or relative), **Permissions…** (`Alt+Enter`; a chmod dialog with read, write and execute boxes and the octal value), **Copy path** (`Ctrl+Shift+C`) and **Delete…** (`Delete`, asks first; a folder goes with everything in it). **New folder…** (`F7`) and **New file…** are in the toolbar and the menu; the new item is selected.
- **Open terminal here** (the terminal button, or the menu) opens a terminal tab on the host in the folder you are in.
- A folder that can't be opened (permission denied, gone) shows a warning with the reason, and the list stays on the folder you were in. While a folder loads for the first time, the list shows a spinner.
- Folder listings are read in the background and kept per folder until you press Refresh or change something in that folder here, so going back and forth is instant.

### Upload and download

- **Upload**: drop files or folders from your file manager onto the list (onto a folder row: into that folder), or use the upload button. Folders upload with everything in them.
- **Download**: right-click and **Download…** to a folder you pick (folders too), or drag files out of the list to your desktop or file manager. A drag fetches the files first (up to 16 MB together; use Download for more or for folders), then the drop copies them.
- The **Transfers** panel shows each file's progress and speed. Cancel one or all; **Retry** a failed or cancelled one. Three transfers run at a time; the rest wait their turn.
- When the target exists, you choose **Overwrite**, **Keep both** (the new one gets a free name such as `report (1).txt`) or **Skip**. With several files in flight, the answer applies to the rest of them.
- A download is written to `name.part` and renamed when complete, so a cancelled one leaves no half file.

### Edit in place

**Edit** (or double-click a file) opens it in the code editor, highlighted by its extension. Edit it and press `Ctrl+S`:

- The file is written atomically: uploaded beside it under a temporary name, given the original's permissions, then renamed over it. A dropped connection never leaves a half-written config file.
- Before writing, PostFree checks that the file on the host still has the size and modified time it had when you opened it. If someone changed it meanwhile, nothing is written: the tab shows what changed on the host (the version you opened compared with the one there now), with **Overwrite** (write yours anyway), **Reload theirs** (discard your edits) and **Keep editing**.
- The tab shows the unsaved dot like other editors, and closing it asks to save.
- Files over 5 MB aren't opened straight away (**Open anyway** does); files that look binary (they hold NUL bytes) aren't opened as text.

## Command snippets

Snippets are saved commands, shared with the workspace: files under `hosts/snippets/`, one per snippet, with a name, the command, a description and labels. The **Snippets** button at the top of the Remote hosts pane lists them, with **New snippet…**.

Snippets can be filed in folders: pick one in the snippet dialog's **Folder** box, or type a new path such as `db/backups` (the folders are made as needed, and one left empty goes). Menus show each folder as a submenu, with **New snippet here…** at its end; the broadcast's snippet list shows the path (`db / backups / Vacuum`). Two snippets may share a name in different folders.

- **Run in the active terminal** types the command into the selected terminal tab (or the last one opened) and presses Enter. A terminal's right-click menu has **Run snippet** too.
- **Run on the selected hosts…** opens a broadcast (below) with it.
- Commands can hold `{{variables}}`: they resolve as a request's do, from the active environment, the globals and the inventory. A variable that isn't defined, and `{{$prompt "Label"}}`, are asked for in one dialog before it runs.

```json
{
  "id": "6f1c…",
  "name": "Disk usage",
  "command": "df -h {{mount}}",
  "description": "Free space on a mount",
  "labels": ["ops"]
}
```

## Run a command on many hosts

Select hosts (or a folder) and right-click **Run a command…**, or right-click an environment or label chip for every host in it. The tab has:

- The **command** (or pick a **snippet**), **Run** (`Ctrl+Enter`), **Cancel** and **Rerun failed**.
- **At once**: how many hosts run at the same time (8 by default); the others wait.
- One row per host: status (OK, the exit code, Error when it couldn't connect or sign in, Cancelled), and the time it took. Click a row for its output and error output.
- **Failed only** filters the rows; **Copy** and **Export** (CSV or text) take the rows shown; **Save as snippet** keeps the command.

When any of the hosts is in a production environment (`prod`, `production` or `live`), PostFree lists them and asks before running. Cancel stops the commands that are running (the server is told to end them) and skips the ones still waiting.

## Limits

- The owner column shows numeric ids: SFTP doesn't send user and group names.
- Saving over a file owned by another user (through the group's write permission) makes you its owner, because the save renames a new file over it.
- Each open file editor uses its own SFTP connection.
- A broadcast keeps up to 256 KB of output per host.
