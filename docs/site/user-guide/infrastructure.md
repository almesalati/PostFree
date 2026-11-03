# Infrastructure inventory

The infrastructure inventory documents the machines and services your APIs run on: hardware, the systems on it, the services those systems expose, and the networks that connect them. It lives in the workspace, next to your collections, so it is versioned, diffed and synced with git like everything else.

The inventory is more than a list:

- A service can be opened as a new HTTP request, and all services can be health-checked at once.
- Addresses and URLs are available as `{{infra.<slug>.ip}}`-style variables, so an environment can point at a device by name instead of a copied IP.
- Devices found by a network scan can be merged into it.
- Problems are reported: unknown references, duplicate IP or MAC addresses, VLANs no network defines, overlapping rack positions.

## Opening it

| From | Opens |
| --- | --- |
| Workspace > **Infrastructure > Inventory** | The inventory home tab. |
| Workspace > **Infrastructure > Rack view** | The rack view tab. |
| Workspace > **Infrastructure > Relationship map** | The relationship map tab. |
| Workspace > **Infrastructure > Validation issues** | The validation issues tab. |
| Workspace > **Infrastructure > Check all services** | Runs the health checks. |

Every entry is also in the [command palette](command-palette.md): type `infra`. Each view is a document tab, like the workspace home and the environments tab, and opening one again focuses it.

## What you can record

| Category | Kinds | Fields |
| --- | --- | --- |
| Hardware | server, switch, router, firewall, access point, NAS, desktop, laptop, UPS, other | Manufacturer, model, serial, location, rack, rack unit and height, CPU, RAM, storage, port count, network interfaces (name, MAC, IP, speed, VLAN), credentials reference |
| Systems | OS host, hypervisor, VM, container | OS, IP addresses, CPUs, RAM, disk, the hardware or system it runs on, credentials reference |
| Services | | Protocol, URL or host and port, the system it runs on, health check (path, expected status, timeout) |
| Networks | | Subnet (CIDR), VLAN ID, gateway, DNS |

Every item also has a name, tags, notes and relations:

- **Runs on**: a system on its host or hypervisor, a service on its system.
- **Connected to**: a cable or link between two items, with the port at each end.
- **Depends on**: a service that needs another one.

## Files

Each item is one YAML file under `infrastructure/`, in a folder per category:

```text
infrastructure/
  hardware/core-switch.yaml
  hardware/pve-1.yaml
  systems/home-assistant.yaml
  services/home-assistant-web.yaml
  networks/iot.yaml
```

The file name is the item's *slug*: its name in lower case, with accents removed and anything other than letters and digits turned into a dash. Renaming an item moves its file. Two items with the same slug get `-2`, `-3` suffixes. The `id` inside the file is the item's identity; relations refer to it.

A hardware file looks like this:

```yaml
id: 3f6c2a4e-8d1b-4a77-9a0e-5b2c7d9e1f00
name: PVE 1
kind: server
manufacturer: Lenovo
model: ThinkCentre M920q
location: Office
rack: Rack A
rackUnit: 12
rackHeight: 1
cpu: i5-8500T
ramGb: 32
nics:
  - name: eno1
    mac: 6C:4B:90:12:34:56
    ip: 192.168.10.20
    speed: 1G
    vlan: 10
credentials: '{{pve_root}}'
tags:
  - lab
links:
  - kind: connected-to
    target: 9b1d0f3a-2c4e-4f6a-8b7c-1d2e3f4a5b6c
    port: eno1
    targetPort: "12"
notes: |-
  Proxmox node.
  Backups go to the NAS.
```

Keys are always written in the same order, with LF line endings and only the fields that have a value, so a change shows up in git as a small, readable diff. Files are written atomically, and a file whose content didn't change is not rewritten.

A file that can't be read (broken YAML, an id another file already uses) is skipped and reported in the workspace notice bar; the rest of the inventory still loads. Fix the file and it loads on the next sync or reopen.

### Keep secrets out

Inventory files are committed and shared. Never put a password or key in them. The **Credentials** field holds a reference such as `{{router_admin}}`: keep the value in an environment's current value or a secret variable, which stay on your machine (see [Variables and environments](variables.md)). The validation issues list warns about a credentials value that isn't a `{{variable}}` reference.

## The views

### Inventory home

Counts by category and kind, a search box (name, address, MAC, tag, notes), category and tag filters, and the list of items. Services show their last health result. Click an item, or select it and press Enter, to open it. A card per category (hardware, systems, services with how many are up and down, networks) filters the list to that category; click it again to show everything.

Right-click an item for **Open**, **Ping and check** (its first IP address, a service's URL or a network's gateway, in **Ping & ports** with ping, ports and TLS), **Add to Host monitor**, **Duplicate** (a copy named "… copy", opened in its editor) and **Delete**. An empty inventory offers **Add hardware**, **Import from a network scan** and **Import YAML**.

The toolbar creates items (**New**), runs **Check all services**, opens the other views, and imports and exports.

### Item editor

One tab per item, with a form for its category. Edits mark the tab as unsaved; **Ctrl+S** saves them (and moves the file if the name changed). Closing an unsaved tab asks first. If a sync changes the item while you edit it, the tab shows the usual conflict bar.

A service's editor has **Open as request**, which creates an HTTP request with the service's URL in the current collection and opens it, and **Check now**.

### Rack view

One drawing per location and rack, with unit 1 at the bottom. Each device is drawn at its rack unit, spanning its height. Devices that overlap are flagged. Hardware without a rack position is listed below the racks. Click a device to open it.

The rack view is also a builder; every change is saved to the device's file at once:

- **New rack** asks for a rack name and a location and adds an empty 42U rack. A rack exists through the devices in it: an empty one is kept until you close the tab.
- Drag a device to another unit, or to another rack. Drag hardware from **Not in a rack** onto a unit to rack it. A dashed outline shows where it will go, its top at the unit under the pointer; it turns red where the device doesn't fit (over another device, or past the top).
- Double-click an empty unit to add new hardware there; it opens in its editor.
- Right-click a unit for **Add hardware at U…**, or a device for **Edit** and **Remove from rack** (the location stays).

### Relationship map

Hardware, systems and services in layers, with lines for *runs on* (solid), *connected to* (dashed) and *depends on* (dotted, with an arrow). Drag to pan, use the mouse wheel to zoom, and choose **Fit** to see everything. Hover a node to highlight its relations; click it to open it.

### Validation issues

| Issue | Severity |
| --- | --- |
| A relation points at an item that doesn't exist | Error |
| The same IP address on two separate machines (a host, the hardware it runs on and its services may share one) | Error |
| The same MAC address on two items | Error |
| Two devices overlap in a rack | Error |
| A VLAN used on an interface that no network defines (checked once you record networks) | Warning |
| A credentials value that isn't a `{{variable}}` reference | Warning |
| A service with no URL or host, a malformed subnet, an unusual *runs on* target | Warning |

Double-click an issue, or press Enter, to open the item.

## Health checks

**Check all services** checks every service with an endpoint and shows *up* or *down* next to it:

- `http` and `https` services get a GET request to the URL plus the health check path. They are up when the status matches the expected status, or is 2xx or 3xx when none is set. The request goes through the same engine as your requests, so proxy, certificate and timeout preferences apply.
- Other protocols are up when a TCP connection to the host and port succeeds.

The timeout is the service's health check timeout, or 10 seconds. URLs and hosts can use `{{variables}}`, resolved with the active environment.

## Infrastructure variables

Inventory values can be used anywhere variables work, as `{{infra.<slug>.<field>}}`:

| Item | Variables |
| --- | --- |
| Hardware | `ip` (first interface with an IP), `ips` (all), `mac` |
| System | `ip`, `ips` |
| Service | `url`, `host`, `port` |
| Network | `subnet`, `gateway`, `vlan` |

For example, an environment variable `baseUrl` set to `https://{{infra.pve-1.ip}}:8006` follows the device when its address changes. A global variable with the same name wins over an infrastructure value.

## Import and export

| Action | Result |
| --- | --- |
| **Export YAML** | The whole inventory as one YAML document with `hardware`, `systems`, `services` and `networks` sections. |
| **Import YAML** | Reads such a document. Items with an id the inventory already has are updated; the others are added. |
| **Export CSV** | One row per item: category, kind, name, id, addresses, MACs, rack position, URL, what it runs on, tags and notes. |

### Import from a network scan

**Import from scan** on the inventory toolbar adds the devices of the last scan made in **Devices & map** (see [Network tools](network.md)). With no scan yet, it scans your local networks first; the progress shows beside the button, and **Stop** cancels. In **Devices & map** itself, **Export > Add to the infrastructure inventory** adds the devices the list shows, so the search and kind filter choose which ones.

Before anything is written, PostFree says how many devices it found. When they include phones, tablets, TVs, speakers or game consoles, choose **Infrastructure only** to leave those out, or **All** to add everything.

Devices are merged into the hardware list: a device whose MAC address, or else IP address, matches an existing item fills in that item's missing fields and nothing else; the others become new items tagged `discovered`, named after their host name (or vendor and address), with their MAC, IP, vendor and open ports. The scanner's kind becomes the hardware kind (router, switch, server, NAS, desktop); other devices get **Other**, or a kind guessed from their open ports. Run the import again after a later scan: devices already there aren't duplicated.

## Git and sync

Inventory changes are auto-committed and synced like any other workspace change (see [Git](git.md)). After a pull or a branch switch, the inventory reloads; open editor tabs follow the changes, or show the conflict bar if they have unsaved edits.
