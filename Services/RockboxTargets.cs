// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

namespace OrgZ.Services;

/// <summary>
/// The player a Rockbox build runs on, from the <c>Target:</c> line of
/// <c>.rockbox/rockbox-info.txt</c>. The names are those of Rockbox's own installer
/// (<c>utils/rbutilqt/rbutil.ini</c>), cut to one model where the installer lists several.
/// iPod targets are not here: <see cref="DeviceFingerprint.MapRockboxTargetToGeneration"/>
/// gives those a generation.
/// </summary>
internal static class RockboxTargets
{
    /// <summary>The player's name, or null for a target this table does not hold.</summary>
    internal static string? PlayerName(string? target)
    {
        return target?.Trim().ToLowerInvariant() switch
        {
            "archosplayer"       => "Archos Jukebox Player",
            "archosrecorder"     => "Archos Jukebox Recorder",
            "archosrecorderv2"   => "Archos Jukebox Recorder v2",
            "archosfmrecorder"   => "Archos Jukebox Recorder FM",
            "archosondiosp"      => "Archos Ondio SP",
            "archosondiofm"      => "Archos Ondio FM",
            "iriverh100"         => "iriver H100",
            "iriverh120"         => "iriver H120",
            "iriverh300"         => "iriver H300",
            "iriverh10_5gb"      => "iriver H10",
            "iriverh10"          => "iriver H10",
            "iaudiox5"           => "iAudio X5",
            "iaudiom5"           => "iAudio M5",
            "iaudiom3"           => "iAudio M3",
            "cowond2"            => "Cowon D2",
            "gigabeatfx"         => "Gigabeat F",
            "gigabeats"          => "Gigabeat S",
            "sansae200"          => "Sansa e200",
            "sansae200v2"        => "Sansa e200 v2",
            "sansac200"          => "Sansa c200",
            "sansac200v2"        => "Sansa c200 v2",
            "sansam200v4"        => "Sansa m200",
            "sansafuze"          => "Sansa Fuze",
            "sansafuzev2"        => "Sansa Fuze V2",
            "sansafuzeplus"      => "Sansa Fuze+",
            "sansaclip"          => "Sansa Clip",
            "sansaclipv2"        => "Sansa Clip V2",
            "sansaclipplus"      => "Sansa Clip+",
            "sansaclipzip"       => "Sansa Clip Zip",
            "mrobe100"           => "Olympus m:robe 100",
            "ondavx747"          => "Onda VX747",
            "ondavx747p"         => "Onda VX747+",
            "ondavx777"          => "Onda VX777",
            "samsungyh820"       => "Samsung YH-820",
            "samsungyh920"       => "Samsung YH-920",
            "samsungyh925"       => "Samsung YH-925",
            "vibe500"            => "Packard Bell Vibe 500",
            "mpiohd200"          => "MPIO HD200",
            "mpiohd300"          => "MPIO HD300",
            "gogearhdd1630"      => "Philips GoGear HDD1630",
            "gogearhdd6330"      => "Philips GoGear HDD6330",
            "gogearsa9200"       => "Philips GoGear SA9200",
            "creativezenxfi3"    => "Creative Zen X-Fi3",
            "xduoox3"            => "xDuoo X3",
            "xduoox3ii"          => "xDuoo X3 II",
            "xduoox20"           => "xDuoo X20",
            "agptekrocker"       => "AGPTek Rocker",
            "agptekrockernative" => "AGPTek Rocker",
            "aigoerosq"          => "AIGO Eros Q",
            "erosqnative"        => "AIGO Eros Q",
            "rgnano"             => "Anbernic RG Nano",
            _                    => null,
        };
    }
}
