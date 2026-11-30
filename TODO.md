# TODO

Open work for Denon Desktop and the external plugins. Only open items live here: when an item is done, remove it
and add a CHANGELOG entry (the CHANGELOGs and git history keep what was done). Keep each item to one action.

## Live checks (need you)

Each one needs the real devices, and most change them or play media, so they wait for you.

**Receiver and HEOS**
- [ ] Input names from the receiver: after the update, the Control deck gets DVD and AUX2 buttons (the X2400H reports
      them; nothing is renamed or hidden there now), "CBL/SAT" and "AUX1" in the receiver's spelling. Rename one input
      on the receiver (Setup → Inputs → Rename) and hide one (Source Delete): check the Deck, the Zone 2 picker and
      Ctrl+K follow without a restart, or after Reset Links if the receiver does not send the change by itself. Put
      both back after.
- [ ] Volume Memory: switch between the Apple TV, DR1 and TV 2 Charlie and check the volume follows; Morning Jazz
      keeps its own volume. During a Volume Memory fade, Reset Connections must not freeze the app.
- [ ] An input change on the remote gives one `input.changed`, not an extra one (seen once: TV → NET → TV, then
      TV → NET again).
- [ ] HEOS groups (#75): group a second HEOS player (it plays in another room), and check the group volume feels the
      same as the receiver's 0–98 scale.
- [ ] Zone 2 and groups from Ctrl+K: "Turn Zone 2 on", "zone 2 30", "Zone 2: TV Audio", "Mute Zone 2", then "Group
      with <player>", "group volume 20" and "Leave the HEOS group". In the scene editor, pick a Zone 2 source and a
      HEOS player chip, save, run the scene and check both apply.
- [ ] Jukebox with real files: the cover in Now Playing, the Hue colours from the cover, and the next track
      starting at the real end of a FLAC.
- [ ] A real arrival ("arrive home" Shortcut) with the receiver left on and HEOS stopped.
- [ ] Receiver setup check, per input: apply one safe row (Cinema EQ) on one input, switch to another input and read it
      there. The code assumes a `PS` write changes the selected input only, and that a read answers for it. If the
      write changes every input, the per-input rows in the profile become global.
- [ ] Receiver setup check, Undo with two rows (one apply + Undo of ECO was checked on 2026-11-28). Check the
      Reference Level Offset row (it needs Dynamic EQ on) and the Direct / Pure Direct rows (blocked by mode).

**Smart TV and casting**
- [ ] Guide reminders on the real TV: set a bell on a program 6–10 min ahead; at 5 min before, the TV shows the
      message (while on), the PC shows the balloon and the log says "TV reminder: …". A series bell from "For you".
- [ ] Phone remote: bells in the TV tab (with `tv.remind`, `tv.reminders`, `tv.remind_cancel`) and the reminder on
      the phone when it is open.
- [ ] Guide tab with the real TV: the log says "TV guide: tvtid.tv2.dk gave 7 days …" and "N of the TV's 125 channels
      have a schedule"; the deck shows the right film on TV 2 during a film; one Watch on a show on now switches the
      channel (ask first). Try an XMLTV feed (for example epgshare01's DK1) for Rai 1, HISTORY2 and CNBC.
- [ ] A wake from deep standby (TV off for hours) with "Chromecast on this TV" on Automatic.
- [ ] A cast from the iPhone while the TV is off: the cast stays (no switch to Live TV).
- [ ] "Wake TV (WoL) when Denon powers ON" without a MAC: the Denon coming on wakes the TV through the Chromecast
      (HDMI-CEC). Power On without a MAC did (2026-11-29); the wake the Denon asked for did nothing and logged nothing.
      Since v2.10.55 a failure is a warning naming the setting: try again and read it.
- [ ] Chromecast: add one by IP with Auto-Discover on, run Discover, and check the card stays connected and
      play/pause works; stop an app to Backdrop and check a media command says no app takes it; artwork shows
      (YouTube, and a LAN server such as Plex if there is one).
- [ ] Chromecast speaker groups (#79): a group from the Google Home app shows as "Speaker group"; cast to it and check
      its card, play/pause and volume, and that Insights counts the listening once (not once per speaker).
- [ ] Netflix on the Chromecast: check if play/pause commands work (it shares only "Netflix" as the title).

**Apple TV and HomePod**
- [ ] Pair the Apple TV again (a wrong PIN must refresh the page); now playing and artwork after wake and sleep; a
      wake automation cut short by sleep.
- [ ] Apple TV and HomePod cards (#79): artwork shows on the cards, and the `now-playing` action returns it as an
      image. Add by IP with an Apple TV's and a HomePod's address (also both HomePods of the pair, one by one).
- [ ] Apple TV commands that change the TV (`key`, `launch-app`, `power-on/off`), and Denon automations on wake and
      sleep.
- [ ] Apple TV: the 35 s standby grace (power button → `standby`); Pause greyed out on DRTV live and enabled on DRTV
      on-demand; DRTV autoplay to the next episode (look for the log line "Playback queue shows …").
- [ ] HomePods: both speakers and the stereo pair link and show what plays; unplug one HomePod of the pair for one
      discovery pass and check the pair keeps its name and link.
- [ ] HomePod: a full listening session in Insights (play for more than 15 s), Apple Music started on the HomePod
      itself, and Play/Pause/Next.
- [ ] HomePod volume (HomePod 0.7.0): the card shows the volume; Vol −/+ moves it 5 and the Home app
      agrees; a change in the Home app shows on the card; the pair moves as one. With music on a HomePod,
      Insights' Right now lists it under Elsewhere with its artwork.
- [ ] HomePod stereo pair, leader move (HomePod plugin 0.6.0): make the other HomePod the leader
      (restart the leading HomePod, or play to the pair from another device), and check the log says "a stereo
      pair's leader moved (mDNS announcement); discovering now" within a minute and the card stays linked. If the
      log instead says "not listening to mDNS announcements", note the reason. The installed app has an inbound
      UDP firewall rule; a fresh install without it would hear no announcements.
- [ ] Plugin sessions after a crash (Apple TV 0.9.0, HomePod 0.6.0, Chromecast 0.10.0): while an Apple TV, Chromecast or HomePod
      session runs (more than 15 s), end Denon Desktop in Task Manager, start it again, and check the log line "Did
      not stop cleanly last time … Closed n open session(s)" and the `session.ended` with `reason: "app_crashed"`
      (Insights or the `media` event log) at the time of the kill (within a minute).

**Hue and Home Assistant**
- [ ] Hue Music Sync on, restart the app: the log says "Started 50 Hz Hue Entertainment DTLS stream", and Hue moves
      to the station that plays on.
- [ ] Hue Entertainment area picker: with two areas, pick the other one while Music Sync streams.
- [ ] Home Assistant with a webhook: mute the receiver; the webhook gets `MuteChanged` at once (not a
      `VolumeChanged` 400 ms later) and the HA sensor's `muted` follows.
- [ ] Home Assistant against a real server: the Input Booleans pill filters the tiles; a light switched in HA
      changes its tile at once (live updates); a wrong token shows "Home Assistant rejected the token" with no
      retry loop; a restarted HA server is picked up again.

**The app on the PC**
- [ ] YouTube and Cinema: Watch a track (Cinema opens once, after the cast), nudge the sync and check the next track
      keeps it; Vol + at the safe volume; "Allow in firewall" twice gives one rule. (The HUD buttons and Save Offset
      were checked on 2026-11-28.)
- [ ] Tune the Cinema Offset by ear (250 ms now; meters move slightly before the beeps with the metronome FLAC; try
      300–400 ms). It also times the lyrics and the video. If one value cannot fit all, add a separate meter trim.
- [ ] Meters: the DENON badge during PC Cast (in sync with the speakers) and the MUTED badge; ROOM mode with a real
      microphone (the mic opens and closes as the hints say, the gate and AGC on real TV audio, Hue beats).
- [ ] Accessibility: Narrator reads the symbol buttons, the command palette and the unsaved-changes banner; YouTube
      duration badges read well in Light.
      Then Tab through Settings, Scenes, Stations, Cast and the three plugin pages: Narrator reads each field and
      symbol button by name and speaks the status lines when they change.
- [ ] Look at the empty states (YouTube, Stations presets and Radio Explorer, the Cast jukebox) in Dark and Light:
      they show only with no saved data, so on a fresh profile (`--data-root`).
- [ ] Uninstall with "Launch at Windows startup" on: the startup entry is gone. The next in-app update downloads,
      starts and shows notes without the download list.
- [ ] Station logos: the Deck and the phone remote show the TuneIn logo for a saved station (DR P6 Beat), now over
      https. Give another station its own logo (an https address, then an image file on this PC) and Save Changes:
      the Deck, the phone remote and the MCP now-playing card (show_now_playing) show it. Untick "Look up on TuneIn"
      on a third station without an own logo: it shows no logo, and the log has no TuneIn search for it.
- [ ] Update the app while a YouTube track casts: after the restart the log says "was casting when the app closed",
      and the Deck shows the track's title and cover again.
- [ ] Update the app while a Jukebox track casts: after the restart the log says "was casting when the app closed",
      the Deck shows the track's title and cover again, and the next track follows. Only the Jukebox resumes (not the
      YouTube track that played before it).
- [ ] Seek inside a Jukebox FLAC or MP3 from the HEOS app, if it offers a scrub bar for the app's stream: the music
      jumps there. Then let the track end: today the Jukebox does not move on after a seek (a read from the middle to
      the end looks like a tag probe to the relay). If HEOS seeks, make the relay tell the two apart.
- [ ] Skins and windows: the first start on a small screen (1366 × 768, or 1920 × 1080 at 150 %) picks Compact; a
      second monitor with another scale opens at the right size; the tray flyout and Cinema window in Light and in
      each skin; the plugin grid with six or more plugins in a narrow window.
- [ ] iPhone phone remote (the web app): remove the old icon, scan the QR code, Add to Home Screen, and open it: it
      opens full screen with the new icon, paired. In Dark and Light, and with a large Text Size. Lock the phone for a
      minute and unlock it: the volume and now playing catch up at once (the dot says Live). Drag the volume number
      sideways and hold + : the receiver follows. A press and hold on the power button puts the receiver in standby.
      iOS 18: a tap gives a light haptic tick. Ask the user before any of these touch the receiver.
- [ ] iPhone phone remote TV tab, with the TV on (ask the user first): On now lists the top channels, a channel opens
      its day, and Watch switches the TV to it. With the TV off, Watch says to turn it on.
- [ ] iPhone phone remote during Live TV (v2.10.58): the Now card shows the channel's logo on a light plate, also
      as a guest, and the TV tab's rows show the logos.
- [ ] The phone remote over plain HTTP has no offline page (iOS allows a service worker only over HTTPS): when the PC
      is off, the home-screen app shows Safari's own error. Needs HTTPS on the LAN (a local certificate) first.
- [ ] MCP in Claude Desktop: the now-playing card's play/pause button, the other cards, and which protocol version it
      chooses. Claude Desktop has no Denon server set up yet (its config takes stdio only, so the local HTTP server needs
      a bridge such as `mcp-remote`, then a restart of Claude Desktop). Claude Code 2.1.332 chooses 2026-07-28: it
      starts with `server/discover`, no `initialize` (checked on v2.10.44, 2026-11-29).
- [ ] #77 iPhone: switch the "arrive home" Shortcut to the webhook token (Cast & Remote → WEBHOOK TOKEN), and check
      it still runs; with LAN only on, it works on the home Wi-Fi and gets 403 over mobile data with a VPN.
- [ ] #63 after the update that encrypts (the receiver, Hue, the LG TV and an MCP client were checked on
      2026-11-28): the phone remote still pairs with the old owner token, Hue Music Sync starts its DTLS stream (the
      client key), and Home Assistant connects with its token (no Home Assistant was set up on the test PC).
- [ ] #78 plugins on SDK 2.3 (Apple TV 0.7.0, HomePod 0.4.0, Chromecast 0.8.0; loading, connecting, discovery and the
      encrypted Apple TV key were checked on 2026-11-28): a watch session of more than 15 s shows in Insights for
      each, and the three pages look as before in Dark and Light.
- [ ] #78 Plugins page: run an action with input from its form (for example Chromecast `set_volume` with a level), a
      wrong value shows the message, and Cancel closes the form. The Hue, LG TV and Home Assistant pages look as before
      in Dark and Light and in each skin.

## Releases

- [ ] Code signing for the installer and exe: removes the SmartScreen warning and lets the in-app update check who
      made the installer, not only that it arrived intact. A signed SHA256SUMS needs a signing key too (#62).

## Features (GitHub issues)



## Known gaps and ideas

**Receiver**
- [ ] HEOS radio is one Volume Memory source ("HEOS Music"); stations differ in loudness. Idea: a key per station.
- [ ] Receiver setup check: profiles for other families (2018+ X-series, Marantz) from their protocol files; the
      bundled profile is checked against the X2400H manual and the protocol file only. Its per-model overrides are
      tested but unused. The forum sources behind some recommendations (Reference Level Offset by use, Restorer) could
      not be read, so they are second-hand. The sub trim has no target on purpose (sources disagree): it only warns
      at -12 and +12.
- [ ] Receiver setup check: a Smart Scene step that applies a use ("films") and an MCP tool that reads the check
      (read-only). Not built: the check holds the command gate for a few seconds, and a scene already holds it.

**Meters and radio**
- [ ] Radio meters: check the beat timing against the speakers; if needed, a radio delay setting
      (`RadioPlaybackClock.AssumedStartDelay`). A HEOS favorite, or a station another app started, has no URL for the
      app, so it stays simulated.
- [ ] ROOM mode limit: a perfectly steady sound (a test tone, a hum) for more than ~8 s becomes the noise floor and
      closes the gate.

**Audio tags**
- [ ] Not read yet: APEv2 tags (some .aac and .mp3 rips), covers in the WMA Metadata Library object, Ogg FLAC
      (.oga). A raw .aac length counts the encoder's priming frame (about 23 ms at 44.1 kHz); ADTS has no delay field.

**Automations** (from the "Evening Conductor" stress test, 2026-11-29)
- [ ] Plugin state: Apple TV and Chromecast report no status details yet (only health), so a check can test only that
      they are connected.
- [ ] A phone notification action: needs a decision on the channel first (an iPhone Shortcut, a push service, the
      HomePod).
- [ ] Plugin parameter checks: Home Assistant checks only the entity id format, not that the entity exists.

**MCP**
- [ ] Ask instead of refusing: input-required results (`InputRequiredException` with an elicitation) to confirm a
      volume above the safe ceiling, power off, or which Chromecast. Needs a client that supports it.
- [ ] Room-state updates reach only session clients; 2026-07-28 clients get none until the SDK fans out resource
      updates over `subscriptions/listen` (csharp-sdk #1662). Claude Code is one of them (2.1.332 uses 2026-07-28).

**Automations and plugins**
- [ ] A node that two branches reach runs once per branch. A "join" node would need run state.
- [ ] The Automations editor and the Brain page save at once and have no unsaved-changes banner. If they get a Save
      button, add them to `SettingsEditorAreas`.
- [ ] HomePod: "Interrupted" (MRP state 3) shows as paused; check what Siri, a timer or a disconnecting AirPlay
      sender report.
- [ ] Apple TV: test more apps (Netflix, TV 2 Play, YouTube) for titles and series/episode fields.

**Decided 2026-11-29, to build**
- [ ] List the LG TV actions `tv.button`, `tv.launch_app`, `tv.type_text` and `tv.open_url` in `GetActions` (with
      parameters and device checks), so automations and the Plugins page can use them.
- [ ] Replace JsonSchema.Net in the receiver profile check with a small validator of our own (the schema is simple),
      so no maintenance-fee agreement is in the app; update THIRD-PARTY-NOTICES.

**UI**
- [ ] A UI to pin a channel logo (today only `ChannelLogoOverrides` in the Smart TV plugin's config.json). Infokanalen,
      Lokal infokanal, Eventkanalen and Kanal Hovedstaden/Tegnsprog have no logo in tv-logos at all.

