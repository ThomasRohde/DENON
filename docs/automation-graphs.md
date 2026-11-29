# Automation graphs

An automation is a small graph: one or more **trigger** nodes start it, **condition** nodes choose a path, and
**action** nodes do things in order. Graphs are saved in `settings.json` (`automationGraphs`) and edited in the node
editor, a page that the app serves on `127.0.0.1` (the Insights server) and shows in its own window.

## Graph JSON

```json
{
  "id": "g-3f9a1c",
  "name": "Receiver on in the evening → lights",
  "enabled": false,
  "cooldownSeconds": 120,
  "nodes": [
    { "id": "n1", "type": "trigger.event", "x": 80, "y": 120,
      "config": { "event": "power.changed", "filter": "stream=avr, to=on" } },
    { "id": "n2", "type": "condition.time", "x": 340, "y": 120,
      "config": { "from": "17:00", "to": "01:00", "days": "Daily" } },
    { "id": "n3", "type": "action.plugin", "x": 600, "y": 80,
      "config": { "pluginId": "philips-hue", "actionId": "hue.all_on" } }
  ],
  "edges": [
    { "from": "n1", "port": "out", "to": "n2" },
    { "from": "n2", "port": "yes", "to": "n3" }
  ]
}
```

- `id`: graph ids and node ids are short strings (letters, digits, `-`, `_`). Node ids are unique in a graph.
- `x`, `y`: the node's top-left position on the canvas, in canvas units. Only the editor uses them.
- `config`: a flat map of strings. Plugin action parameters use keys `p:<name>`, e.g. `p:roomId`.
- `edges`: `port` is the output port of `from`. Every node except a trigger has one input.
- `filter` (on triggers and conditions): `key=value` terms, comma-separated, all of which must match;
  `key!=value` for "not"; `a|b` for either value (`source=DR1|TV 2`; `source!=DR1|TV 2` matches neither);
  `key>50`, `key>=50`, `key<50`, `key<=50` compare numbers (a missing or non-number value never matches). `stream`,
  `device` and `origin` test the event itself, other keys its data.

## Node types

| Type | Group | Output ports | Config |
|---|---|---|---|
| `trigger.event` | trigger | `out` | `event` (e.g. `power.changed`, `cast.*`), `filter` (`key=value, key!=value`) |
| `trigger.webhook` | trigger | `out` | `hook` (name in `POST /api/hooks/{hook}`), `filter` |
| `trigger.schedule` | trigger | `out` | `time` (`HH:mm`), `days` (`Daily`, `Weekdays`, `Weekends`) |
| `trigger.app_launch` | trigger | `out` | `processes` (comma-separated, without `.exe`) |
| `trigger.source` | trigger | `out` | `source` (a source name such as `DR1`, `Netflix`, `Media Player`; empty for any), `filter` (`kind=tv_channel`, `from=…`) |
| `condition.event` | condition | `yes`, `no` | `filter`: tests the data of the event that started the run |
| `condition.time` | condition | `yes`, `no` | `from`, `to` (`HH:mm`, may pass midnight), `days` |
| `condition.receiver` | condition | `yes`, `no` | `power` (`any`, `on`, `standby`, `idle` = standby, or on with HEOS stopped or paused; another input is never idle), `input` (code or empty), `muted` (`any`, `yes`, `no`), `minVolume` and `maxVolume` (optional, 0–98: the volume must be in that range) |
| `condition.recent_event` | condition | `yes`, `no` | `event` (names, comma-separated, `*` suffix allowed), `seconds` (1–3600), `filter` (e.g. `origin=external`): yes when a matching event happened that recently; the triggering event never counts |
| `condition.source` | condition | `yes`, `no` | What plays now, as Volume memory names it: `source` (names, `a|b` for either; empty for any), `kind` (`any`, `tv_channel`, `tv_app`, `cast`, `appletv`, `input`). No in standby and while the TV has not said what plays |
| `action.scene` | action | `out` | `sceneId` |
| `action.plugin` | action | `out` | `pluginId`, `actionId`, `p:<name>` parameters |
| `action.receiver` | action | `out` | `command` (`power_on`, `power_off`, `mute`, `unmute`, `volume`, `input`, `sound_mode`, `zone2_on`, `zone2_off`, `zone2_volume`, `zone2_source`, `zone2_mute`, `zone2_unmute`, `group_with`, `ungroup`, `group_volume`, `sleep_timer`, `dynamic_volume`, `dynamic_eq`), `value` |
| `action.delay` | action | `out` | `seconds` (1–600) |
| `action.learned_volume` | action | `out` | `pin` (optional, 0–98): without it, sets the Volume memory level of what plays now; with it, pins what plays now at that level first, so Volume memory keeps it there and stops learning it (Forget on the Volume memory page undoes it). Capped at the safe volume |

`trigger.source` fires on `source.changed`, which Volume memory publishes when what plays through the receiver changes
and holds for 5 s. Its data: `source` (the name), `kind` (`tv_channel`, `tv_app`, `cast`, `appletv`, `input`), `key`
and `from` (the source before). A source change an automation caused does not start it.

A receiver volume set by an automation is capped by the safe-volume ceiling (Settings → MCP, `MaxSafeVolume`), as for
AI agents: nobody watches an automation when it runs. The same cap applies to `zone2_volume` and `group_volume`.

The `value` of `action.receiver` by command:

- `volume`, `zone2_volume`, `group_volume`: a whole number 0–98, the number on the receiver's display.
- `input`: an input code (`TV`, `NET`). `sound_mode`: a sound mode (`MOVIE`).
- `zone2_source`: a Zone 2 source code (`TV`, `NET`, `SOURCE` for the main zone's source). Other text is refused.
- `group_with`: HEOS player names (or ids), comma-separated. This receiver leads the group and the players play what it
  plays. `ungroup` takes this receiver out of its group (a leader ends the group). `group_volume` sets the volume of the
  group this receiver is in.
- `sleep_timer`: minutes 1–120, or `off` (or `0`). `dynamic_volume`: `off`, `light`, `medium`, `heavy` (or the codes
  `OFF`, `LIT`, `MED`, `HEV`). `dynamic_eq`: `on` or `off`.
- The other commands take no value.

## How a run works

1. A trigger fires with an event: a room event, a webhook call (its JSON fields are the event data), a schedule or an
   app start. The graph runs only if it is enabled and that trigger is out of its cooldown: each trigger has its own
   cooldown (`cooldownSeconds`), so a busy trigger (a source change) never blocks another one of the same graph (a
   webhook). Only a run that acts (a scene, plugin or receiver step ran or failed) starts the cooldown; a run whose
   checks said no, or that only waited, gives it back. A trigger that the cooldown blocks is written to the activity
   log (at most once a minute per trigger).
2. Graphs that one event (or one tick) starts run side by side, each from that moment: a graph that waits holds up
   neither the others nor the next event. The runner walks the edges from that trigger. An action runs, then its `out` edges run in the order they were made.
   A condition follows `yes` or `no`. A node with several outgoing edges runs each branch in turn.
3. A run stops after 100 steps. Graphs must have no cycles (the editor and the server refuse them).
4. Loop protection as for room event rules: events caused by an automation never start an event trigger, event
   triggers wait at least 10 s per trigger, and more than 20 event-started runs in a minute pause event triggers for a
   minute. Webhooks are not paused. Only runs that acted count: a run whose checks said no gives back its cooldown
   and its loop-guard count, since it cannot have caused a loop.
5. A webhook call starts its automations itself and waits up to 4 s for them, then answers
   `200 { hook, automations: [name], results: [{ automation, outcome, message }], message }`. `outcome` is `ran`,
   `nothing` (its checks said no; the message says why), `skipped` (in its cooldown; the message says until when),
   `paused`, `failed` or `running` (still busy after 4 s; its message says how long its Wait steps take at most, for
   example "goodnight: running; it waits up to 5 min 5 s in all"). `message` has one line per automation, for example
   `iPhone: arrive home → Morning Jazz: nothing to do: the receiver is on`. An iPhone Shortcut shows it with
   Get Dictionary Value `message` → Show Result.

## Editor API (Insights server, `127.0.0.1`, cookie key)

The editor page is `/automations/` (assets `/automations/editor.js` and `/automations/editor.css`). Requests that
change something (`PUT`, `POST`, `DELETE`) must send the header `X-Denon-Request: 1` and an `Origin` that is the
server's own (browsers send it on these methods), and, when they have a body, the content type `application/json`.
A body over 512 KB gets `413`. All answers are JSON.

| Request | Answer |
|---|---|
| `GET /api/automations` | `{ graphs: [Graph], runs: { [graphId]: Run }, paused: bool }` |
| `GET /api/automations/catalog` | `Catalog` (below) |
| `GET /api/automations/events?limit=30` | `{ events: [{ ts, stream, device, event, origin, data }] }`, newest first |
| `PUT /api/automations/{id}` body `Graph` | `200 { graph }` or `400 { error, problems: [{ nodeId?, message }] }` |
| `DELETE /api/automations/{id}` | `200 { deleted: id }` |
| `POST /api/automations/{id}/enabled` body `{ enabled: bool }` | `200 { graph }`: changes only `enabled` of the saved graph (the on/off switch) |
| `POST /api/automations/{id}/test` body `{ dryRun: bool, triggerNodeId?: string, data?: { key: value }, graph?: Graph }` | `200 Run`; with `graph`, that unsaved graph runs instead of the saved one (the editor's Dry run sends its draft this way and saves nothing). `data` is the event data the run's conditions see: the editor sends a selected trigger's "Dry run with data" field (`source=DR Ramasjang, kind=tv_channel`), on a dry run only |

`Run`: `{ at, graphId, trigger, dryRun, success, summary, steps: [{ nodeId, outcome, message }] }` where `outcome` is
`ran`, `yes`, `no`, `failed`, `skipped` or `would-run` (dry run). `runs` in the list holds the last run per graph.

`Catalog`:

```json
{
  "nodeTypes": [
    { "type": "trigger.event", "group": "trigger", "title": "Room event", "description": "…",
      "ports": ["out"], "hasInput": false,
      "fields": [
        { "key": "event", "label": "Event", "kind": "event", "required": true, "help": "…" },
        { "key": "filter", "label": "Only when", "kind": "filter", "placeholder": "stream=avr, to=on" }
      ] }
  ],
  "scenes": [{ "id": "movie-night", "name": "Movie Night" }],
  "pluginActions": [{ "pluginId": "philips-hue", "pluginName": "Philips Hue Lighting", "actionId": "hue.all_on",
                      "name": "All Hue Lights On",
                      "parameters": [{ "name": "roomId", "type": "string", "description": "…", "required": false }] }],
  "eventNames": ["power.changed", "input.changed", "…"],
  "inputs": [{ "code": "TV", "name": "TV Audio" }],
  "soundModes": ["MOVIE", "STEREO", "…"],
  "webhookBaseUrl": "http://192.168.1.31:18925/api/hooks/",
  "maxSafeVolume": 65
}
```

Field `kind` values: `text`, `number`, `time`, `days`, `select` (with `options: [{ value, label }]`), `event`
(free text with `eventNames` as suggestions), `filter`, `hook`, `scene`, `pluginAction` (picks `pluginId` +
`actionId`, then shows the action's parameters as `p:<name>` fields), `input`, `soundMode`.
