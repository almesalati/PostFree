# Server management and logs

For a Linux host in [Remote hosts](remote-hosts.md), PostFree can show what the machine is doing and run the usual fixes over the same SSH connection: a **server tab** with an overview, services, processes, ports and Docker, and a **log view** that follows the journal, log files and container logs, of one host or several merged by time. Nothing is installed on the server: everything is ordinary commands (`cat /proc/…`, `systemctl`, `ps`, `ss`, `docker`, `journalctl`, `tail`).

## Opening them

| From | Opens |
| --- | --- |
| A host's right-click menu > **Manage server** | The host's server tab (one per host; opening it again focuses it). |
| A host's right-click menu > **Logs** | A log view of the host's journal (focuses the host's open log view, if there is one). |
| **Logs** in the server tab's toolbar | The same. |
| **Logs** in the server tab's **Docker** section | A new log view of the selected container. |

## The server tab

The header shows the host, a **production** pill when its environment is `prod`, `production` or `live`, how often the section on screen is read again (2, 3, 5 or 10 seconds) and **Refresh** (`F5`). Only the section on screen is read, and only while the tab shows; a hidden tab reads nothing.

### Overview

- **Cards**: the system (`/etc/os-release`), kernel and architecture, host name, uptime, CPU count and model, and the user you are signed in as.
- **Health**: disks 90 % full or more (95 %: critical), a 5-minute load over the CPU count (twice: critical), swap over half used, under a tenth of the memory available, and failed systemd units. **Show** opens the section to look at.
- **Charts**: CPU, memory, network (received and sent) and disk I/O (read and written) over the last 60 readings. Each reading is one command that reads `/proc/uptime`, `/proc/stat`, `/proc/meminfo`, `/proc/net/dev`, `/proc/diskstats` and `/proc/loadavg`; rates are the difference between two readings over the server's own clock. Loopback traffic and partitions, device-mapper, RAID and loop devices are left out so nothing counts twice.
- **Filesystems** (`df`, without tmpfs, overlay and squashfs) with a bar each, and the **network interfaces** with their addresses.

### Services

Every systemd unit of the chosen type (service, timer, socket, mount, target or all), failed ones first, with a coloured dot (green active, red failed, amber changing, grey inactive), its state and whether it starts at boot. Filter by name or description. Select a unit for its `systemctl status` and its newest 200 journal lines, and **Start**, **Stop**, **Restart**, **Reload**, **Enable** or **Disable** it.

### Processes

A top-like table: PID, user, CPU %, memory %, resident memory and the command line, read again at the tab's interval. CPU % is the share of one CPU since the previous reading, as top shows it (the first reading shows ps's lifetime average). Sort by CPU, memory, PID, user or command; filter by command, user or PID; **Tree** nests children under their parents (a filter keeps the path to each match); **Pause** stops the refresh. **End process…** asks for the signal: **Terminate** (TERM) or **Kill** (KILL).

### Ports

Listening TCP and UDP sockets (`ss -tulpn`) with the process that owns each. Other users' processes show only to root, so the list is read through sudo when that needs no prompt or the stored password answers it. **Open tunnel** forwards a port on this computer to a TCP listener (the same port number when it is free here, else any free port); it is listed under **Tunnels** in the Remote hosts pane, where you stop it.

### Docker

Shown when the host has `docker`: every container, running ones first, with its image, status and ports. **Start**, **Stop**, **Restart**, and **Logs** for its log in a log view. When your user isn't in the `docker` group, the commands go through sudo.

## sudo and production hosts

Changes (unit actions, ending another user's process, docker without group access) run as root:

- Signed in as root: the command runs as it is.
- With the host's password stored (the host dialog): `sudo -S` reads it from the command's standard input. It is never part of the command line, so it isn't in the server's process list or shell history.
- Without a stored password: `sudo -n`, which works only where sudo needs no password; otherwise the tab says so.

On a production host, **Stop**, **Restart** and **Disable**, container stop and restart ask first. Ending a process always asks.

## The log view

A log view reads one or more **sources**, each its own stream:

| Source | Reads | Settings |
| --- | --- | --- |
| **Journal** | `journalctl -o json` | Unit (empty: all), lowest priority, since and until (journalctl's syntax: `2024-05-01 10:00`, `-1h`, `today`), this boot only. |
| **Log file** | `tail -F` (follows rotation) | The path; **Browse…** lists `/var/log` (and its folders) over SFTP. |
| **Docker container** | `docker logs -t` | The container name or id. |

Each source also has the lines of history to start with (500), **Keep reading** (follow new lines; a journal source with an until time doesn't), and **sudo** (read as root, for files only root may read). The source chips at the top show each one's state; select one to change its settings and **Apply** (it starts again, and its earlier lines go), stop it, or remove it with its lines. **Add source** adds one like the selected, to point at another host, unit, file or container: the lines of every source merge into one list by time, with a **Source** column.

### Levels and times

Each line gets a level and, when it has one, its own time:

- Journal lines: their priority (0-2 critical, 3 error, 4 warning, 5 notice, 6 info, 7 debug) and time.
- JSON lines: a `level`, `lvl`, `severity`, `levelname` or `log.level` field (words, or pino/bunyan numbers), and a `time`, `timestamp`, `ts` or `@timestamp` field.
- nginx and Apache access logs: 5xx error, 4xx warning, others info, and the request time.
- nginx error logs (`[error]`), ISO timestamps at the start of a line, syslog's `May  1 10:00:00`, docker's timestamps.
- Otherwise a level word near the start (`ERROR`, `WARN`, `INFO`…, or logfmt `level=`). Lines without a time take the time they arrived.

Levels are coloured (critical and error red, warning amber). The chips show every line, or debug, info, warning or error and above (lines without a level count as info).

### Reading

- **Search** (`Ctrl+F`) shows the lines that match, text or a regular expression (the `.*` toggle), with the matches highlighted.
- **Follow** scrolls to new lines as they arrive (`End` in the list turns it back on); **Pause** holds new lines (counted) until **Resume**.
- **Jump to** a time (`14:05`, `14:05:30`, `2024-05-01 14:05`, `Enter`) selects the first line at or after it and stops following.
- **Wrap** long lines, **Copy** the selected line, **Export** the listed lines to a file, **Clear** the list (the streams go on).

## Limits

- Linux only. A host marked Windows, or one whose `uname` isn't Linux (macOS, BSD), gets a note instead of the sections.
- The log view keeps the newest 50,000 lines; older ones fall out of the list and the export.
- Times without a zone (syslog, nginx error logs) are read as this computer's local time: hosts in another time zone merge offset by the difference.
- Journal sources bring every field of each entry over the connection; a busy journal with a large history takes a moment to load.
