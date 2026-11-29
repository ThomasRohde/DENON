# Changelog — HomePod plugin

Released separately from Denon Desktop with tags `homepod-vX.Y.Z`.

## [Unreleased]

## [0.7.0] - 2026-11-29

Needs Denon Desktop **2.10.49** or later (Plugin SDK 2.6). An older Denon Desktop does not load it and says why.

### Added
- **Volume.** Each speaker card shows the HomePod's volume (0–100, its own scale as the Home app shows it) and has
  Vol − and Vol + (5 steps). The `set-volume` action (`device`, `level` 0–100) sets it, and the status details carry
  `volume`. Over MRP: the plugin asks the volume once after linking (GET_VOLUME) and follows the HomePod's volume
  changes; a stereo pair is set as one (its cluster id). Changes of other AirPlay speakers are not this one's.
- **A misspelt device shows in a dry run.** The plugin checks an automation's `device` parameter against the HomePods it
  knows (name, id or address, or a pair member), so a dry run or the automation check says "No HomePod 'X'. Known: …" instead of a
  real run failing later. Nothing is checked before the first discovery.

### Changed
- **State colours.** The card's connection dot and status use the host's state colours (Success, Warning, Danger)
  instead of fixed hues, so a theme that recolours a state reaches the plugin too. Nothing looks different today.

## [0.6.0] - 2026-11-29

Needs Denon Desktop **2.10.43** or later (Plugin SDK 2.5). An older Denon Desktop does not load it and says why.

### Changed
- **Sessions survive a crash.** The plugin saves its open listening sessions to `open-sessions.json` in its data folder every
  minute, and at once after one starts or ends, and deletes the file on a clean stop. After a crash or a kill, the
  next start closes them with `reason: "app_crashed"` at the time they were last seen (shared
  `WatchSessionCheckpoint`). Nothing is saved while event logging is off.
- **A stereo pair's new leader is followed within seconds.** The plugin listens to the HomePods' mDNS
  announcements (port 5353, shared with Windows; nothing is sent). When a HomePod's AirPlay `igl` key says the
  leader of a saved pair moved to the other HomePod, discovery runs after 3 s (at most every 30 s) instead of at
  the next pass, 10 minutes later. Only with automatic discovery on. Without the announcements (multicast
  dropped, port in use) the next pass still finds it.

## [0.5.0] - 2026-11-28

Needs Denon Desktop **2.10.39** or later (Plugin SDK 2.3). An older Denon Desktop does not load it and says why.

### Added
- **Artwork on the speaker cards** (#79). Each card shows the saved artwork of what plays (96 px, read and decoded
  off the UI thread). Without artwork it says "No artwork".
- **`includeImage` on `now-playing`** (#79), as in the Chromecast plugin: the action returns the saved artwork as an
  image (JPEG or PNG, at most 2 MB). `includeImage=false` skips it.
- **Add by IP** (#79): an address box and an **Add by IP** button on the page, and the `add-device` action. The
  plugin sends a unicast DNS-SD query to that address (port 5353), for a network that blocks multicast. The saved
  speakers are asked in the same query, so the second HomePod of a stereo pair joins the first as one speaker.
  Only the leader of a saved pair is asked, so its other HomePod's silence never counts as a missed reply: Add by
  IP never splits a saved pair.

### Changed
- **Artwork is written whole and off the read loop** (#79), as in the Apple TV plugin: to a temporary file first,
  then moved into place, and the cache check no longer runs on the loop that reads the HomePod's messages.
  Artwork larger than 4 MB is not saved.

## [0.4.0] - 2026-11-28

Needs Denon Desktop **2.10.39** or later (Plugin SDK 2.3). An older Denon Desktop does not load it and says why.

### Changed
- **Shared plugin code** (#78): DNS-SD discovery and the listening sessions now use the code the external plugins
  share (`external-plugins/Shared`), and the page uses the SDK's theme and skin helpers (`Denon.App.PluginSdk.Wpf`)
  instead of the Apple TV plugin's copies. Discovery, sessions and the page work as before. A pause now counts from
  the moment the HomePod paused (it counted from the last check before).
- **BouncyCastle 2.7.0** (#72), the same version as the Hue plugin in Denon Desktop (it was 2.5.1). The package
  versions now come from the repository's `Directory.Packages.props`.

### Fixed
- **A stereo pair stays a pair when one HomePod misses a discovery reply** (#49). The pair's leader has no pair id
  of its own, so a missed reply from the other HomePod made the pair a single speaker, and a missed reply from the
  leader moved the link to the other HomePod. Now the saved pair keeps its name, members and leader while the
  missing HomePod answers nowhere. After three such passes in a row (about 30 minutes), discovery's view wins. A
  pair that you split in the Home app splits at once, because both HomePods then answer as single speakers.

## [0.3.0] - 2026-11-28

### Security
- **Bad network data can no longer crash Denon Desktop or stall the link** (#35). The shared AirPlay readers check
  every length before they allocate: binary plists (trailer, offsets, object count), data-stream frames (smaller than
  the header or over 16 MB now close the connection, which reconnects, instead of stalling it), HTTP Content-Length
  and protobuf lengths.

### Fixed
- **A PC sleep no longer adds hours of listening time** (#70). Each step counts at most 120 seconds of play, so a
  HomePod that played while the PC slept is logged with the time it was seen playing.
- **A stereo pair whose leader changes keeps one link and one session** (#49). The old link and its listening session
  are closed under the old id before the new one starts. Two single HomePods that become a pair are one speaker,
  so the same music is no longer logged twice. Speakers are matched by the HomePods' device ids, never by name, so
  two HomePods with the same name stay two speakers; a speaker saved by an earlier version still matches its pair.
- **The link comes back when it drops right after it opens** (#50). A close before the plugin listened was missed,
  and the speaker showed "Linked" on a dead connection. A command in flight fails at once when the link closes.
- **Insights: a second of play and then a pause is no session** (#70); it needs 15 seconds of play.
- **Discovery: an empty TXT string no longer hides the entries after it** (#70), and a reserved DNS label type
  drops the packet instead of misreading the rest of it.
- Connections and timers are cleaned up when the remote-control setup fails part-way or the plugin restarts (#70).

## [0.2.1] - 2026-11-26

### Fixed
- **Discovery is logged only when the speakers found change** (sorted, so the same speakers in another order are no
  change). Before, every run wrote the same "HomePod discovery: 2 speaker(s) …, 0 new." line.

## [0.2.0] - 2026-11-24

Needs Denon Desktop **2.8.0** or later. On an older version the plugin does not run: it calls a host method (ReportStatus with details) that those versions do not have. Denon Desktop now refuses a plugin built for a newer Plugin SDK, with a clear log line.

### Added
- **The now-playing hero shows the HomePod while the receiver sleeps:** the title, "artist • app • speaker", the
  artwork, and Play / Pause, Previous and Next that control the HomePod.
- **Artwork:** the plugin asks the HomePod for the artwork of what plays (as the Apple TV plugin does) and keeps the
  newest 40 images in its data folder. `now-playing` returns it as `imageUrl`.
- Structured status details (Plugin SDK 2.1) for the speaker the status line names.

## [0.1.0] - 2026-11-24

First release. Needs Denon Desktop **2.7.0** or later (Insights and the activity feed know HomePod sessions; the
update check finds `homepod-v*` releases).

### Added
- **Discovery:** HomePods on the LAN by DNS-SD, every 10 minutes and with **Discover now**. A stereo pair is one
  speaker ("HomePod Left + Right"), led by the pair's leader; a short AirPlay multi-room group does not merge speakers.
- **No PIN, nothing stored:** a transient pairing (HAP pair-setup with the fixed PIN 3939 and the transient flag) on
  each connection, then the AirPlay 2 remote-control channel with MRP. Reconnects after 5 s, doubling to 1 minute.
  Verified live with HomePod mini on HomePod software 27.2.1.
- **Now playing, live:** app (Apple Music, Podcasts, or the AirPlay sender, for example "AirMusic (AirPlay)"),
  title, artist, album and play state. System sounds (Siri, timers) do not count.
- **Controls:** play, pause, play/pause, next, previous — on the speaker card and as actions for MCP, Smart Scenes
  and hotkeys (`list-devices`, `now-playing`, `discover` too).
- **Listening sessions** (`kind: "homepod"`) on the `media` stream for Insights, one per song, episode or stream.
- **Pause the HomePods when the Denon turns on** (off by default).
