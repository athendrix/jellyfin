using System;
using MediaBrowser.Model.SyncPlay;

namespace Jellyfin.Api.Models.SyncPlayDtos;

/// <summary>
/// Class LoadProgressRequestDto.
/// </summary>
public class LoadProgressRequestDto
{
    /// <summary>
    /// Gets or sets the playlist item identifier of the item being loaded.
    /// </summary>
    /// <value>The playlist item identifier.</value>
    public Guid PlaylistItemId { get; set; }

    /// <summary>
    /// Gets or sets the loading progress, between 0 and 1, or null when the client cannot tell.
    /// </summary>
    /// <value>The loading progress.</value>
    public double? Progress { get; set; }

    /// <summary>
    /// Gets or sets what the client is doing.
    /// </summary>
    /// <value>The load stage.</value>
    public GroupMemberLoadStage Stage { get; set; }

    /// <summary>
    /// Gets or sets how many seconds of media the client has buffered ahead of its playback position, if it knows.
    /// </summary>
    /// <value>The buffered seconds.</value>
    public double? BufferedSeconds { get; set; }

    /// <summary>
    /// Gets or sets how fast the client is downloading the media, in bytes per second, if it knows.
    /// </summary>
    /// <value>The download rate.</value>
    public long? BytesPerSecond { get; set; }
}
