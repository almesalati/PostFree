# Message brokers (RabbitMQ)

PostFree includes a RabbitMQ management client with the pages of the RabbitMQ management plugin's web UI: overview, connections, channels, exchanges, queues and streams, admin, definitions, and the shovel and federation pages. The page on screen refreshes on its own. On top of the plugin it adds a live tail of an exchange or a stream, publishing with publisher confirms, and the firehose tracer.

Brokers are workspace files, so they are versioned and synced with git and shared with teammates like requests. Passwords are not: they stay on your computer.

It talks to the broker in two ways:

- **The management HTTP API** (`/api/…`, the `rabbitmq_management` plugin) for everything the management UI shows and does.
- **AMQP 0-9-1** (port 5672, or 5671 with TLS) for the live tail, publishing with confirms, and the firehose.

Brokers are not reachable from scripts: this is a standalone tool.

## Opening it

| From | Opens |
| --- | --- |
| The **Message brokers** tab of the sidebar (View > **Panels > Message brokers**, `Ctrl+Alt+M`) | The list of the workspace's brokers. Double-click or `Enter` opens one. |
| Workspace > **Message brokers > New broker…** | The broker form. |
| Workspace > **Message brokers > Open broker** | The selected (or first) broker's tab. |

Every entry is also in the [command palette](command-palette.md): type `brokers`.

## Adding a broker

**New broker** asks for:

| Field | Meaning |
| --- | --- |
| Name | How the pane and the tab call it. |
| Management API URL | The management plugin, such as `http://localhost:15672` (with or without `/api`). |
| AMQP URL | `amqp://host:5672` or `amqps://host:5671`. Empty: the API's host on 5672 (5671 for `https`). |
| User | A user with a management tag (`management`, `policymaker`, `monitoring` or `administrator`). The pages it can use follow its tags. |
| Password | Stored in `.postfree/`, protected by the OS keyring. Never in the workspace files, never sent to a collaboration server. |
| Virtual host | The virtual host the lists start on (empty: all of them). |
| CA certificate | A PEM file to trust for TLS, absolute or relative to the workspace. |
| Accept any TLS certificate | For a lab broker with a self-signed certificate only. |

Any field may use `{{variables}}` of the active environment, so one broker can follow the environment's target. **Test connection** signs in and shows the user, the RabbitMQ and Erlang versions and the cluster name.

Right-click a broker in the pane to open, edit, copy its API URL or delete it (only the file: the broker itself is not touched). `F2` edits and `Delete` deletes the selected one.

Brokers can be filed in **groups** (folders), which nest: **New group…** (the folder button at the top of the pane, or the right-click menu) makes one in the selected group. Drag a broker or group onto a group (or onto a broker in it) to move it, or onto empty space for the top level; **Move to** on the right-click menu does the same. To order them yourself, drop a broker onto another broker (or onto a group's top edge): it goes in front of that row, and the order is kept in the files (`seq`). Ctrl+click or Shift+click selects several rows; dragging one of them, or **Move to** on it, moves them all (a row inside a selected folder goes with its folder). A group's row opens and closes with a click on its arrow, `Enter`, or `Right` / `Left`; `F2` renames it, and **Delete…** deletes it with the brokers in it (only the files). **New broker here…** adds one to the group you clicked. **Defaults for new brokers…** on a group sets the management API URL, user and virtual host a broker made in it starts with (a group inside it that sets its own wins); brokers already there don't change. The filter shows matches under their groups.

## The broker tab

The tab's toolbar has the **virtual host** the lists show (or all of them), the **refresh interval** and **Refresh** (`F5`).

### Live updates

- Only the page on screen is read: switching pages reads the new one at once.
- The broker tab refreshes every 5 seconds by default, and a queue, exchange, connection, channel or node tab every 2 seconds. Each tab has its own interval: 1 s to a minute, or **Paused**.
- A tab that is hidden (another tab is in front, or it is in a collapsed pane) doesn't refresh, and nothing refreshes while the window is minimized.
- When the broker doesn't answer, the tab says so and waits longer before each retry (doubling, up to a minute), then goes back to its interval when the broker is back.
- Lists ask for only the columns they show (`columns=`), and the large lists (queues, exchanges, connections, channels) are filtered, sorted and paged by the broker, so a broker with thousands of queues sends one page. A refresh compares the page with what is shown and repaints only when something changed.

### Overview

![The Overview page of a broker: totals, health and the queued messages chart](../images/user-guide/message-brokers-overview.png)

- **Totals**: connections, channels, exchanges, queues, consumers, and messages (total, ready, unacknowledged).
- **Health**: what needs attention, worst first, or **Healthy**. Each line says what is wrong, why it matters and what to do; **Show queues**, **Show connections** and **Show exchanges** open the list it is about, sorted to put it first. It is read every 15 seconds while the overview shows:

  | Line | From |
  | --- | --- |
  | A node is down, or partitioned from others | The nodes |
  | Memory or disk alarm (publishers blocked), or memory above 80% of its limit, free disk under twice its limit, file descriptors, sockets or Erlang processes above 90% | The nodes |
  | A virtual host is down, quorum queues depend on this node, a TLS certificate expires within a month, the node isn't ready, is at its connection limit or its metadata store isn't initialised | The broker's health checks (`/api/health/checks/…`), run on the node that answers the API; a check an older broker doesn't have is skipped |
  | Queues not running (crashed, down, minority…), or holding messages with no consumer (streams excepted), deepest first | Every queue |
  | Connections blocked by an alarm, or in flow control | The connections sorted by state, 500 at most ("or more" when there may be others) |
  | Messages returned or dropped as unroutable | The overview's rates |
  | Deprecated features in use | The broker, once per tab |
- **Charts** of the last ten minutes, from the broker's own samples (one every 10 seconds). Related series share a chart and its axis: **Queued messages** (ready, unacknowledged, total), **Message rates** (publish, confirm, deliver / get, ack, redelivered, unroutable…), **Deliveries** (deliver and get, with and without acks), **Data rates** and **Disk I/O**. A rate that stays at zero is left off its chart. The legend shows each series' current value; hold the pointer over a chart to read every series at that moment. A series keeps its colour wherever it appears.
- **Nodes**: a card per node with its type, uptime and a bar for memory, disk free (how close to the free-space alarm), file descriptors, sockets and Erlang processes against their limits; an alarm is marked with a warning. The table under the cards has the same figures, cores and partitions; double-click a node for its page, which leads with where its memory goes (connections, queues, binaries, message index, tables, metrics and plugins, code and atoms, other, and allocated but unused) as one bar with a legend.
- **Cluster operations** above the node cards: **Rebalance queue leaders…** spreads the leaders of quorum queues and streams over the running nodes; **Reset statistics…** clears the collected rates and chart samples (no queue or message is touched); **Rename cluster…**.
- **About**: cluster name (**Rename cluster…**), RabbitMQ and Erlang versions, node, rates mode.
- **Ports and listeners**, and **Web contexts**.

A note says why when rates or totals are blank. On RabbitMQ 4 with management metrics collection turned off (`management_agent.disable_metrics_collector = true`), the broker reports no rates, queue totals or charts: lists, counts and every action still work, and Prometheus has the metrics. Deprecated features the broker uses are in the health panel.

### Connections and channels

The lists show user, state, TLS, protocol, client, data rates, prefetch, unacknowledged and unconfirmed messages and message rates. Double-click (or **Open**) a connection for its page: data-rate charts, details and its channels. **Close…** closes the selected connections with a reason that is sent to the client.

### Exchanges

**Add exchange…** (type, durable, auto delete, internal, arguments such as `alternate-exchange`), **Publish…**, **Delete…** (the default and `amq.*` exchanges can't be deleted). An exchange's page has its rate charts, details, **bindings from it** and **bindings to it** (**Bind…** and **Unbind…**), **Publish…** and the **Live tail**.

### Queues and streams

**Add queue…** asks for the virtual host, type (classic, quorum or stream), durability and arguments. The arguments the type accepts are listed with what they do (`x-max-length`, `x-message-ttl`, `x-dead-letter-exchange`, `x-delivery-limit`, `x-max-age`…). Type them one per line as `name = value`, or as a JSON object; whole numbers and `true` / `false` keep their type.

**Purge…** and **Delete…** (optionally only if empty or unused) act on the selected queues. In the list, a queue's state has a coloured dot, **Ready**, **Unacked** and **Total** a bar against the deepest queue on the page, **Trend** a line of its total messages over the last ten minutes (one sample a minute, read once a minute), and **Consumers** turns amber when the queue holds ready messages nobody reads. A queue's page has:

- Charts of its messages (total, ready, unacknowledged) and rates, and its details (arguments, policy, features, node, memory).
- **Consumers** and **Bindings** (**Bind…** from an exchange, **Unbind…**).
- **Get messages**: the ack mode (**Nack message requeue true** leaves the messages in the queue; **Automatic ack** and **Reject requeue false** remove them, after a confirmation), the encoding (auto string / base64), how many, and where to truncate the payload. Each message shows its routing key, properties, headers and payload.
- **Publish…** to the queue (through the default exchange).
- **Move messages…** to another queue of the virtual host, with a one-off shovel that removes itself (shown when the shovel plugin is on).
- **Live tail** for streams (see below).

![The Queues page: each queue with its type, state, message counts and trend](../images/user-guide/message-brokers-queues.png)

### Right-click, keys and bulk actions

- Right-click a row (or `Shift+F10`) for its actions: a queue's **Open**, **Publish…**, **Bind to an exchange…**, **Move messages…**, **Purge…** and **Delete…**; an exchange's **Publish…**, **Bind a queue or exchange to it…** and **Delete…**; a connection's **Close…** and **Close every connection of this user…**; a user's **Set permissions…** and **Close their connections…**; a virtual host's **Show its queues**, **Show its topology**, **Restart on a node…** (a virtual host that stopped there) and **Close its connections…**. Every list also has **Copy name** and the grid's copy commands.
- `Delete` deletes, closes or clears the selected rows (after the usual confirmation) and `F2` edits the selected user, virtual host, permission or policy.
- While a filter is typed, the queue, exchange and connection lists offer **Purge all matching…**, **Delete all matching…** or **Close all matching…**: they act on every row the filter matches, on every page, in the toolbar's virtual host. The confirmation shows how many and the first few names; eight calls go out at once, a long run shows how far it is, and a row that went meanwhile is skipped.
- States are coloured the same everywhere: green running, amber flow or starting, red blocked, crashed, down or stopped, grey idle.

### Topology

**Topology** draws the routing of a virtual host (the one picked in the toolbar, or `/` while all are shown):

- Exchanges on the left, the exchanges they feed through exchange-to-exchange bindings next, and queues on the right. Each node sits level with what feeds it.
- Each binding is a curve into its destination, labelled with its routing keys (several bindings between the same two nodes share one curve). The default exchange's implicit bindings are left out.
- A node's colour stripe is its type (direct, fanout, topic, headers; classic, quorum, stream: the legend is above the map). An exchange shows its publish rates in and out. A queue shows its messages, publish rate and consumers, and a bar of its depth against the deepest queue on the map.
- Hold the pointer over a node to light its bindings and dim the rest; its tooltip has the full name and every binding. Double-click a node to open its page, right-click it for its actions (publish, bind, purge, delete, copy name).
- Drag a node to move it (it snaps to an 8-pixel grid); its bindings follow, whichever side of its source it ends up on. Moved nodes keep their place across refreshes and restarts, per broker and virtual host, on this computer (in `.postfree/`, not in the workspace files). **Reset layout** puts them back in the automatic layout.
- Exchanges no binding touches (most built-in `amq.*` ones) are hidden; **Unbound exchanges** shows them. The map draws at most 400 nodes and says how many it left out.

![The Topology page: exchanges linked to the queues they feed, with routing keys on the lines](../images/user-guide/message-brokers-topology.png)

### Publishing

**Publish…** takes a routing key, delivery mode, headers and properties (`content_type`, `correlation_id`, `message_id`, `reply_to`, `expiration`, `priority`, `type`, `app_id`…, one per line), and the payload as text or base64. With **Publisher confirms** (the default) the message goes over AMQP, mandatory, and the tab says whether the broker confirmed it or returned it as unroutable. Without it, it goes through the API, which says whether it was routed.

### Live tail

An exchange's **Live tail** declares a temporary, exclusive, server-named queue bound with a binding key (`#` takes everything on a topic exchange) and shows each message as it arrives. Other consumers keep every message, and the queue goes away with the tail. A stream's tail reads it from an offset (**next**, **first** or **last**) without taking anything. A classic or quorum queue can't be tailed without taking its messages: tail the exchange that feeds it, use **Get messages** with requeue, or the firehose.

The newest 1,000 messages are kept. **Stop**, **Clear** and **Copy payload** are above the list.

### Admin

| Section | Actions |
| --- | --- |
| Users | Add (name, password, tags), edit (tags; a new password or keep the current one), delete |
| Virtual hosts | Add or edit (description, tags, default queue type, tracing), delete (with everything in it) |
| Permissions | Set (configure, write and read regular expressions per user and virtual host), clear |
| Topic permissions | Set (exchange, write and read routing-key patterns), clear |
| Policies, Operator policies | Add or edit (pattern, apply to, priority, definition as `key = value` lines), delete. **Start from** fills in a common policy to adjust: dead-lettering, a message TTL, a max length (drop the oldest or reject new), a max size, expiry of unused queues, a quorum delivery limit, balanced leaders, stream retention, an alternate exchange, federation (operator policies offer only the keys they may set) |
| Virtual host limits, User limits | Set (`max-connections`, `max-queues`; `max-connections`, `max-channels`), clear |
| Feature flags | Enable (after a confirmation: a flag can't be turned off) |
| Deprecated features | Their phase and documentation |

### Definitions

Export the definitions of the whole broker or of one virtual host to a JSON file: users, virtual hosts, permissions, policies, parameters, queues, exchanges and bindings, but no messages. **Import…** reads a file and first shows what it would do, object by object: **Added**, **Changed** or **Unchanged** against the broker. **Import** then sends it. An import adds and updates; it never deletes.

### Firehose

The firehose tracer turns tracing on for a virtual host and shows a copy of every message published to and delivered from it, with its exchange, routing key, properties and payload (the tracer's own `amq.rabbitmq.trace` exchange read through a temporary queue). Tracing costs the broker real throughput: use it on a test broker or briefly. It is turned off when you stop it or close the tab, unless it was already on.

### Shovels and federation

These pages show only when the broker has the `rabbitmq_shovel_management` and `rabbitmq_federation_management` plugins.

- **Shovels**: every shovel's state, source, destination and the reason when it fails. **Add shovel…** creates a dynamic shovel between queues or exchanges of this broker or another (ack mode, delete after), **Restart** and **Delete…**.
- **Federation**: the links' status, and the upstreams with **Add upstream…** (URI, exchange or queue, expiry, max hops, ack mode) and **Delete…**. A federation policy decides what is federated.

### Grids

The lists use the [results grid](databases.md#results-grid) of the SQL client: only the rows in view are drawn, the columns can be resized, `Ctrl+C` copies the selection, and screen readers see a data grid. Click a header to sort (by the broker for paged lists), double-click or `Enter` to open a row (or its value, in the lists without pages).

## Workspace files

Each broker is one file under `brokers/`, such as `brokers/orders-bus.broker.json`, or `brokers/Production/orders-bus.broker.json` in a group (a directory with a `group.json`). The format is in [Workspace files](../workspace-format/files.md#message-brokers). The password is in `.postfree/state.json` under the broker's id, encrypted ([Local state](../workspace-format/local-state.md)).
