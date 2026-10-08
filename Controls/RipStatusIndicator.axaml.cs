// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia.Controls;

namespace OrgZ.Controls;

/// <summary>
/// Play-column glyph for the CD view: shows the rip status of the bound
/// <see cref="OrgZ.Models.MediaItem"/> - grey static spinner (queued), black
/// spinning spinner (ripping), green check (done) - with the blue play icon
/// taking priority when the row is playing. Bindings resolve against the cell's
/// MediaItem DataContext.
/// </summary>
public partial class RipStatusIndicator : UserControl
{
    /// <summary>Whether the column this cell sits in numbers its rows. Off (the default), the number never shows.</summary>
    public bool NumbersRows
    {
        get => _numbersRows;
        init
        {
            _numbersRows = value;
            if (value)
            {
                PositionText.Bind(IsVisibleProperty, new Avalonia.Data.Binding(nameof(Models.MediaItem.ShowPosition)));
            }
        }
    }

    private readonly bool _numbersRows;

    public RipStatusIndicator()
    {
        InitializeComponent();
    }
}
