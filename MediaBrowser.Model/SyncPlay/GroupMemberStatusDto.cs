namespace MediaBrowser.Model.SyncPlay;

/// <summary>
/// Class GroupMemberStatusDto, the readiness of one member of a SyncPlay group.
/// </summary>
public class GroupMemberStatusDto
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GroupMemberStatusDto"/> class.
    /// </summary>
    /// <param name="userName">The user name of the member.</param>
    /// <param name="deviceName">The device name of the member.</param>
    /// <param name="isReady">Whether the member is ready.</param>
    /// <param name="isIgnoringWait">Whether the member has opted out of the group wait.</param>
    /// <param name="stage">What the member is doing.</param>
    /// <param name="progress">The loading progress of the member, between 0 and 1, if known.</param>
    /// <param name="isStalled">Whether the member stopped reporting while the group waits for it.</param>
    public GroupMemberStatusDto(string userName, string deviceName, bool isReady, bool isIgnoringWait, GroupMemberLoadStage stage, double? progress, bool isStalled)
    {
        UserName = userName;
        DeviceName = deviceName;
        IsReady = isReady;
        IsIgnoringWait = isIgnoringWait;
        Stage = stage;
        Progress = progress;
        IsStalled = isStalled;
    }

    /// <summary>
    /// Gets the user name of the member.
    /// </summary>
    public string UserName { get; }

    /// <summary>
    /// Gets the device name of the member.
    /// </summary>
    public string DeviceName { get; }

    /// <summary>
    /// Gets a value indicating whether the member is ready to play.
    /// </summary>
    public bool IsReady { get; }

    /// <summary>
    /// Gets a value indicating whether the member has opted out of the group wait.
    /// </summary>
    public bool IsIgnoringWait { get; }

    /// <summary>
    /// Gets what the member is doing.
    /// </summary>
    public GroupMemberLoadStage Stage { get; }

    /// <summary>
    /// Gets the loading progress of the member, between 0 and 1, or null when the member cannot tell.
    /// </summary>
    public double? Progress { get; }

    /// <summary>
    /// Gets a value indicating whether the member stopped reporting while the group waits for it.
    /// </summary>
    public bool IsStalled { get; }

    /// <summary>
    /// Gets how long the member has been in its current stage, in seconds, when the status was sent.
    /// </summary>
    public double? SecondsInStage { get; init; }

    /// <summary>
    /// Gets how long ago the member last made measurable progress, in seconds, when the status was sent.
    /// </summary>
    public double? SecondsSinceProgress { get; init; }

    /// <summary>
    /// Gets in how many seconds the group stops waiting for the member unless it makes progress, when the status was sent.
    /// Null when the group does not wait for the member.
    /// </summary>
    public double? SecondsUntilGiveUp { get; init; }

    /// <summary>
    /// Gets a value indicating whether the group stopped waiting for the member because it made no progress.
    /// </summary>
    public bool IsAbandoned { get; init; }

    /// <summary>
    /// Gets how many seconds of media the member has buffered ahead of its position, or null when unknown.
    /// </summary>
    public double? BufferedSeconds { get; init; }

    /// <summary>
    /// Gets how fast the member downloads the media, in bytes per second, or null when unknown.
    /// </summary>
    public long? BytesPerSecond { get; init; }

    /// <summary>
    /// Gets a value indicating whether the server transcodes the video for the member, or null when the server is not
    /// converting anything for it.
    /// </summary>
    public bool? IsTranscodingVideo { get; init; }

    /// <summary>
    /// Gets how fast the server transcodes for the member, as a multiple of real time, or null when unknown.
    /// </summary>
    public double? TranscodeSpeed { get; init; }

    /// <summary>
    /// Gets how far ahead of the group position the server has transcoded for the member, in seconds, or null when unknown.
    /// </summary>
    public double? TranscodedAheadSeconds { get; init; }
}
