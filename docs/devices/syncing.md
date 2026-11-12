# Playlists & syncing

Once a device is connected (see [iPods & Rockbox players](ipod-rockbox.md)), you
can browse its library, copy playlists onto writable devices, and eject it
safely.

![Sync settings for a connected device](../assets/screenshots/sync-settings.png)

## Browsing the device library

The device's tracks load into the main grid when you select it in the sidebar.
They're kept separate from your local library - your *Music Library* view won't
be cluttered with device tracks, and vice versa.

Each device also has a **Playlists** entry beneath it in the sidebar:

- **Stock iPods**: playlists come from the iTunesDB.
- **Rockbox / other**: playlists are read from `*.m3u` files in the device's
  `/Playlists/` folder.

## The sync plan

**Sync** runs the device's plan and **Sync Settings** opens the plan itself -
both live on the device's header bar and its sidebar right-click menu (Sync
opens the settings on first use). The plan is per-device and remembered, so
after setup a sync is one click.

- **Music** - all of it: every track in the library, every playlist, and
  Favorites. This is the master tick: while it is on there is nothing left to
  choose, so the options beneath it are hidden. Untick it and they appear. A tick
  covering only some of what is under it shows half-ticked. If the library won't fit in the device's free space, the tracks are
  skipped with a message saying how much room it needs - everything else still
  syncs.
- **Favorites** - written as a device playlist called Favorites, or just its songs
  on a device with no playlists of its own, like a Shuffle.
- **All playlists** - every playlist in your library, worked out fresh on each
  sync, so one you make tomorrow goes too. Untick it to pick individual
  playlists from the list instead; each selected one is written as a native
  device playlist. Not offered on a device with no playlists, like a Shuffle.
- **Podcasts**, **Audiobooks** - each becomes its own section on models that
  support it, and isn't offered on the rest.

A sync makes the device match these choices. Music and playlists that are no longer
chosen are removed - a playlist you deleted in OrgZ included - after OrgZ asks you to
confirm. That includes music put on the device some other way, such as by iTunes or
another computer: the prompt says how many tracks and playlists would go, and choosing
not to remove them keeps everything for that sync.

## Convert to AAC

Tracks go to the device at their library quality, so a lossless library fills an iPod fast.
Tick **Convert to AAC** in Sync Settings and pick 128, 192 or 256 kbps: each track is
converted on the way over, roughly four times as much music for the same space. Your library
files are never touched, and a track already at or below the chosen rate is copied as it is
rather than re-encoded. Tracks already on the device stay as they are until you erase it.

## When the device is full

A sync stops as soon as the device runs out of room and tells you how many tracks didn't
fit; what already copied stays, and nothing half-copied is left behind. Free space by
removing tracks from the device, or erase it, then sync again.

## If a sync is interrupted

A long sync saves its progress about once a minute. If OrgZ closes, crashes or loses the
device partway through, the tracks copied before the last save are on the device and in
its library; sync again and it picks up from there.

## Changing the device during a sync

You can remove a track, rename the device or drag rows on a Shuffle while a sync runs. Each
change waits for the write in progress and is written after it. Several drags in a row are
written once, as the last order.

## Syncing a playlist to a device

Right-click one of your library playlists and choose **Sync**, then the device.
The submenu lists every connected device whose sync tier can take tracks - stock
(Apple-firmware) iPods included; see
[Supported Hardware](supported-hardware.md). With nothing suitable connected it
reads *No compatible devices*.

Syncing copies the **tracks themselves**, transcoding on the way in when the
model can't play the source format (a FLAC becomes ALAC or AAC for a stock iPod;
Rockbox players take the file as-is). It then writes the playlist into whatever
database that generation uses - the Nano 5G's SQLite, the binary iTunesDB, or an
`.m3u8` in the device's `/Playlists/` folder for Rockbox.

OrgZ knows which library file each track on the device came from, so a track is
never copied twice and a live recording is never mistaken for the studio version
of the same song. Tracks put there by iTunes or an older OrgZ are matched on
artist, title, album and length instead. A track whose file is missing locally is
skipped and counted as a failure; the rest still go through.

Cover art is stored once per picture. The device remembers which covers it
already has, so later syncs reuse them instead of writing another copy.

![Syncing a playlist to a connected device](../assets/screenshots/device-sync.png)

The new playlist appears under the device immediately - no reconnect needed.

!!! tip "Keep syncing after you close OrgZ"
    With **Settings → Services → Keep Running After OrgZ Closes → iPod sync**
    ticked, the file copy is handed to the background service, so quitting OrgZ
    mid-sync doesn't abandon it.

## After a sync

OrgZ reads the device back and checks it against the model's
[hardware limits](hardware-limits.md): every track typed, every cover stored, every playlist
entry valid, no file or folder at a filesystem ceiling, the database within what the firmware
can load. The status line reports the worst finding; the log has the full list.

Two problems the checks can find, the sync fixes on the spot: tracks whose cover
art was lost get it rendered back from your library files, and a device where an
older version stored one copy of the cover per track gets tidied so each picture
is kept once. The checks run again afterwards, so the status line describes the
device as it was left.

## Ejecting

Right-click the device and choose **Eject** to safely remove it. OrgZ unmounts
the volume and tears down its sidebar entry once the OS confirms removal. Always
eject before unplugging so an in-progress write (like a freshly sent playlist)
is fully flushed.

On Linux, Eject goes through `udisksctl` (package `udisks2`, part of a desktop
install): every mounted partition of the device is unmounted, then the device is
powered off.

## Troubleshooting

| Symptom | Likely cause |
|---------|--------------|
| Device doesn't appear | Not mounted yet, or (Linux) your user lacks access - see [Installation](../getting-started/installation.md). |
| **Sync** says "No compatible devices" | Nothing is connected whose sync tier can write tracks - a Nano 6G/7G or an iPod Touch, for instance. |
| Sync stops with "ffmpeg wasn't found" | A stock iPod needs ffmpeg to transcode. It ships with the release packages; a build run from source needs it on `PATH`. |
| Wrong model / missing identity | Re-run **Refresh device info**, or boot the iPod into Apple firmware once so OrgZ can read its serial and GUID. |

## Sending tracks to a device

Select tracks, right-click, and choose **Sync**. When more than one device is
connected OrgZ asks which one.

![Choosing a device](../assets/screenshots/device-picker.png)
