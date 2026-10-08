# Playlists

A playlist in OrgZ is a `.m3u8` file in your music folder. There is no separate playlist
database to get out of step with it, and nothing is locked inside OrgZ.

![Playlists in the sidebar](../assets/screenshots/playlists.png)

## Making one

Right-click in the Playlists section of the sidebar and choose **New Playlist...** - or use
**File > New Playlist...** - give it a name, and drag tracks onto it. The file appears in
your music folder immediately as `<name>.m3u8`.

Every change writes straight through - adding tracks, removing them, dragging to reorder,
renaming the playlist. Rename it in OrgZ and the old file is replaced by one under the new
name.

![Naming a new playlist](../assets/screenshots/playlist-name.png)

## Folders

Playlists can be grouped into folders, and folders can hold other folders. Right-click in
the Playlists section (or a folder) and choose **New Folder...**, then drag playlists in.
Dragging one onto empty space below the tree moves it back to the top level.
Click a folder to close or open it; OrgZ remembers which folders you closed.

Folders are OrgZ's alone - the `.m3u8` files all stay flat in your music folder, so no
playlist ever ends up buried fifty directories deep. A playlist remembers where it lives
with an `#ORGZ-FOLDER:` comment line inside its own file. Other players skip the line;
copy the file to another machine and it lands in the same folder there.

Deleting a folder never deletes music: its playlists move back to the top level and their
files stay put.

Folders travel with [library sharing](sharing.md): another copy of OrgZ sees your
playlists in the same folders, and importing one keeps its folder.

## Year and sorting

A playlist can have a year - for a playlist of one album, the album's year. It is stated,
not worked out from the songs, because a mix has no single year. The year lives in the
playlist's own file as an `#ORGZ-YEAR:` line, next to `#ORGZ-FOLDER:`:

```
#EXTM3U
#PLAYLIST:Kylie Minogue - Kylie
#ORGZ-FOLDER:New Albums
#ORGZ-YEAR:1988
```

A full date such as `1988-07-04` counts as its year. Other players skip the line, and OrgZ
keeps it when it rewrites the file after a reorder, a rename or a folder move.

Right-click a playlist and choose **Get Info** to see its details. The folder and the year
can be changed there; saving writes them into the file.

Right-click in the Playlists section (or on a folder) and choose **Sort by Name** or
**Sort by Year**. By year, the oldest comes first, playlists with no year go last, and
playlists from the same year are ordered by name. Folders stay above playlists either way,
and OrgZ remembers the choice. The year also travels with library sharing.

## The header

Above the track list: the playlist's cover art, its name, and a line giving the number of
songs, the year (or the span of years the songs cover), the running time and the size on
disk. When every song in a playlist has the same cover, that cover is shown full size;
any other playlist shows a tile for each of its first four songs.

**Play** starts the playlist from the top in its own order; **Shuffle** plays it in a random
order starting from a random song, and leaves shuffle on, so skipping forward keeps picking
at random. Play is on the playlist's right-click menu in the sidebar too, so you can start
one without opening it.

## Order

The first column numbers each track in the playlist's own order, which is the order it is
saved in. The playing track shows the play icon instead of its number. Drag rows to change
the order; dragging only works while the list is in that order.

Sorting by another column only changes what you see. Click the first column's header to go
back to the playlist's order. To keep a sorted order, right-click the playlist and choose
**Copy to Play Order**.

## Playlists you already have

Drop an `.m3u8` anywhere in your music folder and it becomes a playlist on the next scan.
OrgZ picks up files created by anything - a DJ tool, a text editor, another player - and
there is no import step. Editing a playlist file outside OrgZ is noticed right away, too.

Tracks are matched against your library by path. Entries pointing at files you do not have
are skipped, so a playlist exported from a bigger collection still works for the part you
own.

!!! tip "Paths are relative"
    OrgZ writes track paths relative to your music folder, so a playlist keeps working if
    the library moves to another drive or another machine.

## Deleting

Removing a playlist in OrgZ deletes its file. Deleting the file yourself removes the
playlist from the sidebar on the next scan. Either way there is one thing to delete, not
two.

## Favorites is different

`Favorites.m3u8` is written for other software to read, but never read back - see
[Favorites](favorites.md).
