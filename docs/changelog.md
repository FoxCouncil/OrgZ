# Changelog

## v0.18.0 (Current)

### Playback

- Equalizer presets are OrgZ's own equalizer now and work on every track; a FLAC track with a preset keeps its full bit depth
- Audio CDs play straight from the disc's sectors on Windows and Linux
- Music, audiobooks, podcasts, shared libraries and radio all play through one ffmpeg engine
- Gapless playback: tracks of the same sample rate and bit depth follow each other with no gap, from files, CDs, devices and shared libraries
- 24-bit files keep their full bit depth in every lossless format, not only FLAC
- Seeking is accurate in every format, VBR MP3 and Ogg included
- The track length on the display is the one measured from the file
- A track with a start time starts there instead of jumping to it
- Skipping while paused no longer lets out a moment of the next track
- A podcast or shared track whose connection drops picks up where it broke
- Podcasts over https are refused when the server's certificate is bad, on macOS too
- Podcasts over https play on Linux systems that keep their certificates outside /etc/ssl
- Ogg radio stations show each track's title, artist and cover
- Fixed a crash at the end of a track, or on Next, when every track left in the queue is unticked
- CD tracks and podcasts no longer play with the volume and equalizer of the track before them
- Skipping between CD tracks while paused keeps the play button right
- Stopping a radio station closes its connection
- The level meter drops to zero on pause every time
- On Linux, pausing no longer skips the moment of sound that was already queued
- On Linux, OrgZ accounts for the delay of local speakers when AirPlay speakers play too

### Sharing

- On macOS, a library share no longer leaves a copy of its key in the temp folder each time it starts

### Installer

- libVLC is gone, so downloads are smaller and Linux and macOS no longer need VLC in any form

## v0.17.95

### Installer

- Windows download is about 90 MB smaller and the install about 195 MB smaller: it carried libVLC for two processor types that are never loaded

## v0.17.94

### Playback

- Fixed a one-second stall at the start of a track that follows one with a higher sample rate or bit depth, when no audio output is in use

## v0.17.93

### Library

- Fixed a file with no year or track number showing 0 in the Year and Track # columns

## v0.17.92

### AirPlay

- Fixed a saved speaker password with an accented or non-Latin character being wrong after a restart on macOS

## v0.17.91

### Podcasts

- Fixed a warning being counted in the status bar every five minutes while no music folder is set

## v0.17.90

### Fixes

- Linux: fixed OrgZ ending at start with no window on a system without the X11 libraries libICE and libSM. The AppImage carries them now

## v0.17.89

### Discs

- Fixed a data disc in the drive being reported as a warning each time the drive was checked

## v0.17.88

### AirPlay

- The timing clock answers only the speakers OrgZ is playing to

## v0.17.87

### Devices

- Fixed an iPod whose disk gives no identity reporting three blank drive details

## v0.17.86

### Fixes

- Fixed a freeze on macOS and Linux when the keychain or a disk tool does not answer

## v0.17.85

### Interface

- Get Info and the Rating menu show the same stars as the Rating column

## v0.17.84

### Devices

- Fixed a damaged cache file on a device staying open, which could block Eject

## v0.17.83

### Devices

- Fixed an iPod that OrgZ can't write (Nano 6G/7G, or one whose generation wasn't detected) showing an empty library
- Sync, Erase and Remove are offered only on a device where they work
- Remove names the player: **Remove from Sansa Clip+**

## v0.17.82

### Interface

- The default gap between burned songs in Settings takes any value the Burn dialog does (0 to 5 seconds)

## v0.17.81

### Fixes

- Fixed a track running ahead after a pause or seek while no audio output is working

## v0.17.80

### Fixes

- Removed two hidden visualizer settings that no window could set; one of them took FLAC off the bit-perfect path

## v0.17.79

### Interface

- Warnings and errors show as a count in the status bar; click it for the list

### Fixes

- A closed message log window is released from memory

## v0.17.78

### Interface

- Fixed cut-off text in dialogs: **Previous** in Get Info, **Change ...** in Settings, the AAC bit rate in Sync Settings, the podcast download choice
- Long lines in the message log wrap
- Settings opens tall enough to show every tab without scrolling

## v0.17.77

### Interface

- Dialog buttons are one width

## v0.17.76

### Interface

- Add Radio Station and Add RSS Feed match the other dialogs: Add first, Enter adds, Escape cancels

## v0.17.75

### Interface

- Enter and Escape work in Settings, Get Info, Sync Settings, the message log and every confirm dialog

## v0.17.74

### Devices

- Erase names the player: **Erase iPod…** for an iPod, **Erase Sansa Clip+…** for a Sansa
- A Rockbox player that isn't an iPod shows its model (Sansa, iriver, iAudio, Gigabeat and others)

## v0.17.73

### Interface

- Tooltips on the main window's transport, volume and clear-search buttons

## v0.17.72

### Interface

- One name per command: **Rip CD…** and **Burn Disc…** everywhere, **Sync Settings…** on the device bar
- Removed helper text from Settings and the Add Station dialog; the mini-player options have a **Mini-Player** label

## v0.17.71

### Library

- **Get Info** and the radio codec column show — for an empty field, no longer a hyphen

## v0.17.70

### Stability

- A failure of background work (art, search, download) is logged when it happens, with the name of the work

## v0.17.69

### Stability

- Fixed OrgZ closing when a menu or button action failed; the failure is now logged

## v0.17.68

### Podcasts

- Fixed a podcast sync leaving one temp cover file per show behind

## v0.17.67

### Library

- Fixed group headers of a grouped view staying in memory after the view was left

## v0.17.66

### Podcasts

- Fixed cover pictures loaded from disk staying in memory past the cache limit

## v0.17.65

### Audio output

- Fixed the check for plugged or unplugged outputs running twice at once when a sound system is slow to answer

## v0.17.64

### Radio

- Fixed a freeze when switching away from a station at the moment its stream sent an embedded picture

## v0.17.63

### AirPlay

- Fixed OrgZ sometimes quitting before an AirPlay speaker was told the session ended

## v0.17.62

### Mini-Player

- Fixed each closed mini-player staying in memory and its display going on reacting to the player

## v0.17.61

### Devices

- Added **Eject** on Linux: a device is unmounted and powered off through `udisksctl`, a disc drive opens through `eject`

## v0.17.60

### Library

- Fixed **Get Info** writing an artwork change to the file before **OK**; **Cancel** now leaves the artwork as it was

## v0.17.59

### Sharing

- Renamed **Import Playlist** on a shared playlist to **Copy to Library**, so it no longer shares a name with **File > Import Playlist...**

## v0.17.58

### Library

- Fixed **Rating**, **Sync** and **Sync to Library** in the right-click menu acting on one track instead of the whole selection

## v0.17.57

### Audiobooks

- Fixed **Get Info** on an audiobook showing a radio station's fields in the Summary tab

## v0.17.56

### Library

- macOS, Linux: the track menu says **Show in Finder** or **Show in File Manager**. It said Show in Explorer on every system

## v0.17.55

### Library

- Fixed a track of an hour or longer showing a wrong length in the Music, Favorites, playlist and device lists. A 65-minute track showed as 5:00

## v0.17.54

### AirPlay

- Removed the developer capture that could write AirPlay traffic to a file from released builds

## v0.17.53

### Devices

- Fixed a track, episode or playlist named `..` being written outside a Rockbox or generic player

## v0.17.52

### AirPlay

- A malformed reply from a speaker is refused. Before, it could use up all memory or stall OrgZ

## v0.17.51

### Library sharing

- Discovery answers only computers on the same network, with one reply per service for each query
- Windows: the firewall rules for discovery and sharing admit the local subnet only. Applies when the service is installed again

## v0.17.50

### Podcasts

- A feed added by its address is read up to 64 MB. A larger one is refused

## v0.17.49

### Podcasts

- An episode streams only from an http or https address. A feed that names any other address for its audio has that episode skipped

## v0.17.48

### Podcasts

- A link in show notes, a feed or a station's homepage opens only when it is an http or https address. Before, any address was handed to the system, which could start a program

## v0.17.47

### Background service

- macOS, Linux: the service reads and writes only files that belong to the account it was installed for. Before, it used any file that account named
- macOS, Linux: a service with no recorded account refuses disc, sync and sharing jobs until it is installed again from Settings

## v0.17.46

### Devices

- Fixed podcast episodes arriving on an iPod with a length of 0:00 when their tags could not be read

## v0.17.45

### Devices

- Fixed wrong cover art on the rest of a sync after one track's artwork failed to write

## v0.17.44

### Devices

- Fixed Cancel not stopping a sync to a second device after the first device's sync finished

## v0.17.43

### Devices

- Fixed a lost change or a damaged device database when two things wrote to a device at once (a remove, a rename or a drag during a sync)
- Drags in a Shuffle's list made in quick succession are written once

## v0.17.42

### Library

- Playlist files and data disc file names made on macOS and Linux no longer hold characters that Windows cannot open

## v0.17.41

### AirPlay

- Fixed turning off an AirPlay 2 speaker never finishing on macOS

## v0.17.40

### Library

- Tag edits, cover art changes and ratings are written to a copy of the track and swapped in when complete. A crash during the write no longer damages the track

## v0.17.39

### Library

- Fixed a track being dropped at startup when two files differ only in letter case (Linux and other case-sensitive disks)

## v0.17.38

### Devices

- Removing a track from a device only deletes files on that device. A damaged device database could point at a file on the computer

## v0.17.37

### Devices

- Fixed tracks missing from a Rockbox or database-less player after a folder on it could not be read

## v0.17.36

### Background service

- Windows: the progress file of a disc or sync job is checked again after it is opened, so a folder swapped for a link cannot redirect it

## v0.17.35

### Background service

- Windows: **Settings** refuses to install the service from a folder that can be changed without administrator rights. Use the installer

## v0.17.34

### Background service

- Linux: fixed the service not starting when OrgZ is in a folder with a space in its name
- macOS, Linux: the install file is staged in a private folder

## v0.17.33

### Background service

- A service installed with nobody logged on refuses disc, sync and sharing jobs until it is installed again from Settings. Before, it accepted them from any account

## v0.17.32

### Background service

- Fixed device sync copying files that belong to another account

## v0.17.31

### Playback

- Fixed a track playing at many times speed after its output device was unplugged
- When the only output is unplugged, playback pauses and the default output is selected. Radio stops
- With no output device left, the status bar says so

## v0.17.30

### Background service

- Fixed disc jobs reading burn files and writing rip folders that belong to another account

## v0.17.29

### Library

- The first column numbers tracks in the list's own order. Click its header to go back to that order
- Music and Favorites are in date added order, newest first
- Playlists: the first column replaces the **#** column
- **Copy to Play Order** in the playlist right-click menu saves the current sort as the playlist order
- Fixed drag reordering in a playlist and adding single tracks not updating the list

## v0.17.28

### Library

- Fixed column sorting. Title, Duration, Year, Plays, Track #, Bit Rate, Codec and Country headers did nothing
- A column sort stays when the list refreshes
- Track # sorts by disc and track, Bit Rate by number
- Rating column is sortable
- Fixed clicking the album art jumping to the wrong row in a sorted list. The playing track is centred
- Playing from a sorted list follows the sorted order
- Drag reordering in a playlist is off while a column sort is on

## v0.17.27

### Devices

- Fixed OrgZ not responding before a sync asks to remove tracks. The removal list is now worked out in the background
- Track and playlist removal during a sync shows progress
- Fixed the track list going blank during a sync. Only changed rows are updated now

## v0.17.26

### Devices

- Sync always makes the device match your sync settings. Deleted playlists and music you no longer sync are removed after you confirm
- Removed the **Sync automatically** checkbox

## v0.17.25

### Devices

- Fixed a freeze of up to 30 seconds at the end of a sync to an iPod with many playlists

## v0.17.24

### Podcasts

- **Add RSS Feed…** adds feeds that aren't in the podcast directory: private, premium and self-hosted feeds
- Feeds that need a user name and password: `https://name:password@host/feed`
- **Import OPML…** adds these feeds too
- Private feed keys are kept out of the log

## v0.17.23

### Devices

- Device rows in the sidebar collapse, and OrgZ remembers which ones you collapsed
- The sidebar scrolls when it is taller than the window

## v0.17.22

### iPods

- An iPod whose disk can't be read is shown in the sidebar with a warning instead of being hidden. Nothing is written to it, and it loads once it can be read. Windows only

## v0.17.21

### iPods

- A long sync saves its progress about once a minute. An interrupted sync keeps what it copied

## v0.17.20

### Playlists

- Playlist year, stored in the file as `#ORGZ-YEAR:`. Kept through reorders, renames and folder moves, and shared over library sharing
- **Get Info** for playlists. Folder and year can be edited
- **Sort by Name** and **Sort by Year** in the Playlists right-click menu. By year, playlists without a year go last and ties sort by name

## v0.17.19

### Playlists

- Collapsed playlist folders stay collapsed across restarts and sidebar refreshes

## v0.17.18

### Playlists

- A playlist whose songs all have the same cover shows that cover full size, regardless of tags

## v0.17.17

### iPods

- Sync Settings doesn't offer playlists for devices without them, such as a Shuffle
- A blank iPod is fully identified before setup, so it gets the right database for its model. An interrupted setup is finished on the next plug-in
- No more backups of an empty database after syncing a newly set-up iPod. Backups are only kept when the database has tracks from outside this library. Old backups from earlier builds are removed
- On Windows, OrgZ holds an iPod's drive only while syncing or erasing. Holding it the whole time blocked iTunes restores (error 1418) and Windows format and check
- Erase on an iPod Shuffle reformats the drive the way an iTunes restore does, then sets it up empty. Windows only
- A Shuffle set up by OrgZ gets the same empty library iTunes writes

### Devices

- A sync to a full device stops and says so, instead of failing every remaining track. If nothing fits, it says so before transcoding
- **Convert to AAC** in Sync Settings: 128, 192 or 256 kbps. Off by default. Tracks already at or below the rate are copied as is
- Fixed a just-synced playlist showing twice in the sidebar

### Playlists

- **Play** button on playlists, and **Play** in the playlist right-click menu

### Library

- **Toggle Favorite** moved to the top of the track right-click menu. On a mixed selection it favorites all

## v0.17.16

### iPods

- A new or restored iPod is set up by OrgZ on plug-in: owned by your library, disk use on, and an empty library ready to sync
- A blank iPod is recognised by its USB hardware ID and set up with the same folders and files iTunes creates. Reformatting while plugged in is detected
- On Windows, OrgZ stops a device's drive being ejected by other software while OrgZ is running. Eject in OrgZ still works

## v0.17.15

### Devices

- A device renamed while plugged in is picked up right away. On an iPod the new name is also written to the iPod

## v0.17.14

### iPods

- Fixed **Sync** and **Sync Settings** missing on an iPod Shuffle. Sync Settings offers playlists on a Shuffle; it gets the songs, not the playlist
- Fixed playlists created after setup never syncing. Sync Settings has a single **Music** option for everything (all songs, playlists and Favorites); unticking it shows the individual choices, including **All playlists**

### Library

- Fixed a crash on startup after a folder rename that only changed capitalisation. Duplicate tracks are merged on the next start, keeping their playlist positions

## v0.17.11

### Playlists

- A one-album playlist shows the album cover full size instead of a four-tile grid
- Year or span of years under the playlist name
- **Shuffle** button on playlists

## v0.17.10

### Library sharing

- Playlist folders show up on the other machine, and importing a playlist keeps its folder

## v0.17.9

### iPods

- Device tracks are tied to the library file they came from. No duplicate copies on re-sync, and live and studio versions with the same name are kept apart. Tracks from iTunes or older OrgZ versions are matched on artist, title, album and length
- Covers already on the device are reused instead of written again
- Lost or duplicated cover art found after a sync is repaired in the same sync

## v0.17.8

- Device hardware limits (FAT32 file and folder limits, Classic track and database memory limits, Rockbox browser limit) are checked before and after every sync. The status line shows the worst finding; the log has the full list
- New tracks are spread across the fifty music folders like iTunes does
- Cover art files roll over before the 4 GB file limit, like iTunes does. Covers written past the limit were lost
- **Hardware Limits** page in the manual

- Fixed synced music missing from the Artists, Albums, Genres and Playlists menus on iPod Classic, Nano 3G/4G and similar. Tracks weren't marked as music. Existing tracks are fixed at the start of the next sync without re-copying
- Album art is stored once per cover instead of once per track. Saves space and loads faster
- Fixed some covers being skipped during sync. They're now extracted from the file first
- Sync your entire music library: **Music** in Sync Settings. If it doesn't fit, it is skipped with a message saying how much space it needs, and the rest of the sync continues
- Sync Settings button on the device header bar
- Syncing a device that's being ejected says so instead of doing nothing
- Fixed sync plans failing on iPods with the binary database
- The "No music on this device yet" message clears with the first synced track
- The capacity bar updates during a sync
- Faster sync when transcoding: tracks are converted in parallel while earlier ones copy

## v0.16.1

### Playlists

- Fixed playlist row alignment in the sidebar. Clicking a folder opens and closes it

## v0.16.0

### Playlists

- Playlist folders, nested to any depth, from the sidebar right-click menu or the File menu. Drag playlists in and out. The `.m3u8` files stay where they are; the folder is stored as an `#ORGZ-FOLDER:` line, which other players ignore
- Playlist files edited outside OrgZ are picked up immediately
- New Playlist and New Folder in the File menu and the sidebar right-click menu. Removed the "New Playlist..." sidebar row

## v0.15.1

### Performance

- Smoother scrolling in long lists. Rating stars are drawn directly, and rows aren't re-measured while scrolling

## v0.15.0

### macOS

- Intel build alongside Apple Silicon. Both signed with a Developer ID and notarized, and each updates from its own architecture

### Playlists

- `#` column with the playlist order, plus track number, duration and year
- Sorting by another column keeps the playlist order; click `#` to go back to it
- Favorites has the library's columns
- On a device or shared library, `#` is the position in the playlist, not on the album

### Settings

- Controls that need the background service are disabled together when it is stopped

## v0.14.0

### Playlists

- Playlists are `.m3u8` files in your music folder. Any `.m3u8` you put there becomes a playlist
- Favorites is saved as `Favorites.m3u8`
- Drag a selection onto Favorites to favorite all of it
- Right-click on a multiple selection acts on the whole selection

## v0.13.2

### Fixes

- The Windows installer registers the background service, so disc and iPod operations don't ask for consent each time
- The library sharing checkbox follows the service when it is started or stopped

## v0.13.1

First release built and published from a tag by the pipeline.

### Playback

- Replay Gain normalizes to -14 LUFS without clipping
- Rescan the whole library's Replay Gain from Settings

## v0.12.0

First release with AirPlay, and the first per-machine installer. Covers everything since v0.4.20.

### AirPlay

- Stream to AirPlay 2 receivers (HomePod, Apple TV, Mac), with or without the local sound device
- Pairing with password-protected receivers. Passwords are stored in the operating system's credential store
- Now-playing on the speaker: title, artist, album, elapsed time and cover art
- Speaker buttons and Siri control playback in OrgZ: play, pause, next, previous, stop
- Volume slider picks up the speaker's level and follows it
- Output picker shows receivers as idle or playing, and asks before taking over one in use
- Local and AirPlay outputs stay in sync when playing to both

### Discs

- Rip audio CDs to WAV, FLAC or MP3 with AccurateRip, MusicBrainz metadata and embedded cover art
- Burn audio and data discs, with CD-TEXT, erase and Red Book checks
- CD-TEXT is read from the disc, so burned discs are identified without a lookup

### iPods and devices

- Read and write across iPod generations, including artwork, playlists, podcasts and audiobooks
- Rockbox device support
- Sync runs in the background and keeps going when the window is closed

### Library, radio, podcasts, audiobooks

- Podcasts with per-show sync, category browsing, add by RSS, and OPML import and export
- Audiobooks resume at the furthest chapter and show progress
- Curated radio catalogue, plus your own stations
- Star ratings saved to POPM and Vorbis tags
- Bit-perfect FLAC playback at the file's native rate
- Encrypted library sharing with another copy of OrgZ, including playlists and favorites

### Installing

- Windows MSI that installs for all users and registers a background service, so disc and iPod access don't ask for consent
- Updates are checked quietly and installed from the **Help** menu when you choose
- Encoders are bundled on every platform

## v0.4.20

- Abstracted list view system with config-driven columns and context menus
- Playback context - navigate freely while music continues from where you started
- Click album art / track info to jump to the currently playing item
- iTunes-style two-line track display with synchronized marquee scrolling
- Animated indeterminate seek bar for live radio streams
- Search clear button
- View state persistence across restarts (scroll position, selection, search, filters)
- Radio tags formatted with middot separators
- Consolas font baseline compensation for Fluent theme controls
- Darkened status bar background for better contrast

## v0.4.0

- Initial release
- Local music library scanning with metadata extraction
- Radio Browser and SHOUTcast integration
- Favorites system
- Windows SMTC and taskbar integration
- File system watching for library changes
