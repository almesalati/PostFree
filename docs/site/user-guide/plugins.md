# Plugins

A plugin adds to PostFree: commands and shortcuts, sidebar panes, tabs, Preferences pages, status bar items, right-click entries on requests, response viewers, Remote hosts actions, importers for other file formats, tools for the [MCP server](mcp.md), and hooks that see and change the requests you send. A plugin comes as one `.pfplugin` file. You install it from a file on your computer; PostFree has no plugin gallery and never downloads one.

## Trust: there is no sandbox

**A plugin runs inside PostFree with your full permissions, and there is no sandbox.** It can read any file you can read, use the network and reach into the app itself. Install a plugin only if you trust where it came from.

- **Plugins aren't signed.** The publisher shown for a plugin is only what its package says, so it is marked as unverified.
- **A plugin with request hooks can read and change your requests**, including `Authorization` headers, tokens and other secrets.
- **A plugin can ask for access to your workspace.** The install prompt says so in red: *requests* means it can list them, send them with your variables and secrets, read the responses and add collections; *variables* means it can read and set them, secrets included. The app refuses these to a plugin that didn't ask, but that is a promise about the plugin contract, not a sandbox.
- **Any plugin can ask what you are working on**: the workspace's and environment's names, and the selected request's name, method and URL. The app removes passwords from that URL and masks query values with secret-looking names, but a secret under an ordinary name, such as `?key=abc`, still reaches the plugin. It doesn't say so at install, because no plugin has to declare this.
- **A plugin can crash the app.** See [After a crash](#after-a-crash).
- **Plugins never come from a workspace.** They are installed per user on this computer, so cloning a workspace can't run a teammate's code. Nothing about your plugins is sent to the server.

## Install a plugin

1. Open **Tools > Extensions…** (or type `extensions` in the [command palette](command-palette.md)).
2. Choose **Install from file…** and pick the `.pfplugin` file.
3. Read the consent prompt, then choose **Install**. **Cancel** is the safe choice and nothing is written.
4. Choose **Restart now** in the banner at the top of the Extensions window, or restart whenever you like.

The prompt shows what the package claims to be and everything it declares, in plain words. It always warns that this isn't a sandbox, and it warns again if the plugin declares request hooks or asks for access to your workspace. Install is unavailable when the package is damaged or was made for another contract version.

No code of the plugin runs during the install, and none runs until you first use something it added.

**Updating:** install a newer version's file. The prompt reads *Update Hello from 1.0.0 to 1.1.0* and lists what is new and what is gone. **If the new version adds request hooks or asks for more access, you get the same warning as a new install**, so an update can't quietly gain access to your requests. Installing an older version is allowed, with a warning, as the way back from a bad update. The running version stays until the restart, and the plugin stays enabled or disabled as it was. To install the same version again, uninstall it and restart first.

## Enable, disable, uninstall

![The Extensions window with a plugin selected](../images/user-guide/extensions.png)

Search the list by name or publisher, or filter it by state (Enabled, Disabled, Problems). Select a plugin in the Extensions window to see its version, publisher, what it adds and any problems. Each of these takes effect after a restart:

| Button | Effect |
| --- | --- |
| **Disable** | The plugin stays installed, and at the next start nothing of it appears or runs. It keeps running until then. |
| **Enable** | The plugin starts at the next start. For a plugin that failed, this also means trying it again. |
| **Uninstall** | The plugin's folder is removed at the next start. Its private data folder is kept, so a later reinstall finds its settings, unless you tick the box to delete it too, which can't be undone. |
| **Cancel uninstall** | Keeps it after all, until the restart that would have removed it. |

**Restart now** closes the main window, which asks about unsaved work as usual, then starts the app again. If you cancel at that question, nothing restarts.

If a plugin's folder can't be moved aside at startup, the uninstall stays pending, the app tells you, and it tries again at the next start. Another running copy of PostFree that has already loaded the plugin keeps using it until that copy closes; any files left behind are cleared at a later start.

## What a plugin adds

Everything is read from the plugin's manifest. A plugin's code loads the first time you use one of these, so an installed plugin you don't use costs next to nothing.

| It adds | Where you find it |
| --- | --- |
| Commands | The menu it names, usually under **Tools**, and the command palette |
| Shortcuts | On those commands, in the cheat sheet (`F1`) and in **Preferences > Keyboard**, under the plugin's name |
| Sidebar panes | The sidebar's tab strip and **View > Panels** |
| Tabs | **Tools > *plugin name***. A tab stays in your session; if its plugin is gone, the tab says so, and it works again when the plugin returns |
| Preferences pages | One entry per plugin in **Preferences** |
| Remote hosts actions | A host's actions in [Remote hosts](remote-hosts.md). They get the host's name and address, never its credentials |
| Importers | [Import](import-export.md): the open dialog shows their files under **All supported files** |
| Status bar items | The status bar, on the right. They show the plugin's chosen title until it first runs |
| Request entries | Right-click a request in the sidebar, under the plugin's name |
| Response viewers | An extra choice beside **Tree** on responses of the types they handle. Bodies over 2 MB ask first |
| MCP tools | In [MCP clients](mcp.md), while the MCP server is on |
| Request hooks | Nothing to click: see below |

A plugin's shortcut is not bound if a built-in shortcut or an earlier plugin has the keys, or if it has no `Ctrl`, `Alt` or function key, because it would take keys from typing. The Extensions window lists this under the plugin's problems.

For `.json`, `.yaml`, `.yml` and `.txt` files, a built-in format that matches the content wins over a plugin that claims the extension.

**Long-running commands** show in the status bar with **Cancel** once they have taken over a moment, so you can always see what a plugin is doing. Cancel stops the app waiting and asks the plugin to stop. A plugin that ignores it keeps working in the background until you close the app.

## Request hooks

A hook runs just before a request goes out and can change it, and it runs again when the response arrives. The change applies to that one send. It never reaches the saved request or the workspace file.

**Hooks run on a request tab's own HTTP or GraphQL send.** That includes **Send and download**. A plugin can ask to run a hook in collection runs and in monitors on this computer too: the install prompt and the Extensions window say which hooks do, and a hook that fails there counts as an error of that request. Other hooks don't run there, and none run in monitors on the server, scripts (`pf.sendRequest`), OAuth2 token requests, or WebSocket, gRPC, SSE, Socket.IO and MQTT sessions. So **a request a hook signs from its tab goes out unsigned from places the hook does not run.**

The [console](console.md) shows what happened, ahead of the request's own row. It names the plugin, the hook and which parts changed, and shows no values:

```text
Plugin "Sample plugin", hook "Add X-PostFree-Sample" changed the request: the header X-PostFree-Sample.
```

The console row and the response pane's Request section show what was really sent.

- **The first send** after the app starts waits for the plugin to load, up to 10 seconds. **Cancel** works during the wait.
- **Each hook has 2 seconds.** A hook that fails or overruns is skipped for that send, the request goes out as it was, and the console has an error naming the plugin and hook.
- **File and multipart bodies** stream from disk and hooks can't read them, so a hook can't sign one.
- Hooks don't see cookies from the jar or Digest and NTLM credentials, which are added later.

## Safe mode

Start the app with `--no-plugins` to turn plugins off for one session:

```text
PostFree --no-plugins
```

Nothing of any plugin loads, and none of their commands, panes or tabs appear. **Tools > Extensions…** shows a banner saying so and still lists your plugins, so you can disable or uninstall the one causing trouble. **Restart with plugins on** in that banner starts the app normally again.

## Development mode

A **Development mode** banner in the Extensions window, and a plugin labelled **Development**, mean the app was started with `--plugin-dev <folder>`, which plugin authors use to [run a plugin from its build folder](../developer/writing-plugins.md#run-it-from-its-build-folder). That plugin runs for this session only, without the install prompt, and with your full permissions, like any other. Only the command line can do this: not a setting, and not a workspace. If you didn't start the app that way, check the shortcut you started it from.

## After a crash

**If the app stops while a plugin is loading**, the next start disables that plugin and tells you. Its row in the Extensions window shows **Failed** with the reason. Choose **Enable** to try it again, or **Uninstall** to remove it. Plugins load at the same time, so another plugin loading at that moment is disabled too; enable it again.

**If a plugin fails to load without stopping the app**, by throwing an error or taking more than 10 seconds, its row shows **Failed** for this session, and the next start tries it again.

**If an error comes from a plugin's button or view**, the app shows it as a message on that plugin and carries on.

**If the app keeps crashing later on**, the app can't tell which plugin was responsible, so nothing is disabled for you. Start with `--no-plugins`, disable your plugins in the Extensions window, then enable them one at a time and restart after each.

## Where plugins are kept

Under `plugins` in the [settings folder](install.md#where-postfree-keeps-its-files): on Windows, `%APPDATA%\PostFree\plugins`. See [Local state](../workspace-format/local-state.md#application-data). To write your own, see [Writing plugins](../developer/writing-plugins.md).
