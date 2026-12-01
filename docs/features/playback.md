# Playback

OrgZ decodes with the `ffmpeg` that ships with it, so it handles most audio formats and streaming protocols. Lossless files reach your outputs sample for sample at their own sample rate and bit depth.

![Now playing](../assets/screenshots/now-playing.png)

## Controls

- **Play/Pause**: Toggle playback
- **Previous/Next**: Navigate within the current playback context
- **Volume**: Slider with mute and max buttons
- **Seek Bar**: Click or drag to seek within a track (disabled for live streams)

## Shuffle and Repeat

- **Shuffle** (++s++) plays the context in a random order. Choose whether it shuffles by song or by whole album in **Settings → Playback**.
- **Repeat** (++r++) cycles between off, repeat-all (the whole context), and repeat-one (the current track).

## Playback Context

When you start playing a track, OrgZ captures a snapshot of the current filtered list as your **playback context**. This means:

- Auto-advance plays the next track from where you started
- Previous/Next navigate within that same list
- Switching views doesn't interrupt playback
- Starting a track from a different view creates a new context

![The play queue](../assets/screenshots/queue.png)

## Gapless Playback

Tracks that play one after the other have no gap between them, so live albums and mixes run through as they were made. It works for library files, device tracks, shared libraries, audiobook chapters and CD tracks, and needs no setting. It also works with shuffle and repeat.

- OrgZ opens the next track a few seconds before the current one ends. You can still change the queue until the end of the track.
- Each track's volume adjustment, equalizer preset and Sound Check level change exactly where the next track starts.
- Two tracks with a different sample rate or bit depth still have a short gap: the output has to open again in the new format. In a lossless file every sample is played.
- Next, Previous and a track's stop time end a track early, so there is no join to hide.
- On macOS, AAC tracks can end with up to 23 ms of silence, because the decoder there doesn't remove the padding that AAC adds. Other formats aren't affected, and neither are Windows and Linux.

## Live Streams

Radio streams show a "LIVE" duration and an animated progress indicator instead of a seek bar. The track info display follows what the station plays, from ICY metadata or from an Ogg stream's own tags and cover.

## Navigate to Playing

Click the album art or track info area at the top to jump to the currently playing item in its source view.

## Mini-Player

A compact always-handy player strip with transport controls, the seek bar, and now-playing info - for when you don't need the full window.

![The mini-player](../assets/screenshots/mini-player.png)

## Per-Track Options

OrgZ supports per-track volume adjustment, equalizer presets, and start/stop time markers (configured via the track info dialog).

## System Integration

OrgZ mirrors playback to the operating system so hardware and on-screen media controls work:

- **Windows**: media keys (play/pause, next, previous), taskbar thumbnail-toolbar buttons, and System Media Transport Controls.
- **macOS**: the Now Playing panel and media keys.
- **Linux**: MPRIS over the session bus - media keys and the desktop's now-playing panel (GNOME, KDE, XFCE, `playerctl`).

## Where the sound goes

The speaker icon beside the volume slider picks the output device, and more than one can be ticked at a time - including AirPlay receivers on your network. See [AirPlay](airplay.md).

If the only output is unplugged while something plays, playback pauses and OrgZ selects the system default output. Press play to carry on there. Live radio stops instead of pausing. Other ticked outputs keep playing when one of several is unplugged.
