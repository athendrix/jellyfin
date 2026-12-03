#nullable disable

using System;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.SyncPlay;

namespace MediaBrowser.Controller.SyncPlay
{
    /// <summary>
    /// Class GroupMember.
    /// </summary>
    public class GroupMember
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="GroupMember"/> class.
        /// </summary>
        /// <param name="session">The session.</param>
        public GroupMember(SessionInfo session)
            : this(session, null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="GroupMember"/> class.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <param name="displayName">The name shown for the user to the group, or null to show the user name.</param>
        public GroupMember(SessionInfo session, string displayName)
        {
            SessionId = session.Id;
            UserId = session.UserId;
            UserName = string.IsNullOrWhiteSpace(displayName) ? session.UserName : displayName;
            DeviceName = session.DeviceName;
        }

        /// <summary>
        /// Gets the identifier of the session.
        /// </summary>
        /// <value>The session identifier.</value>
        public string SessionId { get; }

        /// <summary>
        /// Gets the identifier of the user.
        /// </summary>
        /// <value>The user identifier.</value>
        public Guid UserId { get; }

        /// <summary>
        /// Gets the name shown for the user to the group: the display name when the user has one, the user name otherwise.
        /// </summary>
        /// <value>The username.</value>
        public string UserName { get; }

        /// <summary>
        /// Gets or sets the ping, in milliseconds.
        /// </summary>
        /// <value>The ping.</value>
        public long Ping { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether this member is buffering.
        /// </summary>
        /// <value><c>true</c> if member is buffering; <c>false</c> otherwise.</value>
        public bool IsBuffering { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether this member is following group playback.
        /// </summary>
        /// <value><c>true</c> to ignore member on group wait; <c>false</c> if they're following group playback.</value>
        public bool IgnoreGroupWait { get; set; }

        /// <summary>
        /// Gets the device name of the session.
        /// </summary>
        /// <value>The device name.</value>
        public string DeviceName { get; }

        /// <summary>
        /// Gets or sets what the session is doing while the group waits for it.
        /// </summary>
        /// <value>The load stage.</value>
        public GroupMemberLoadStage LoadStage { get; set; } = GroupMemberLoadStage.Unknown;

        /// <summary>
        /// Gets or sets the loading progress of the session, between 0 and 1, or null when unknown.
        /// </summary>
        /// <value>The loading progress.</value>
        public double? LoadProgress { get; set; }

        /// <summary>
        /// Gets or sets the time, in <see cref="System.Environment.TickCount64"/> milliseconds, the session last showed signs of life to the group.
        /// </summary>
        /// <value>The time the session was last seen.</value>
        public long LastSeen { get; set; }

        /// <summary>
        /// Gets or sets the time, in <see cref="System.Environment.TickCount64"/> milliseconds, the session last made measurable progress
        /// towards being ready: a new stage, more buffered, or the server transcoding further for it.
        /// </summary>
        /// <value>The time of the last progress.</value>
        public long LastProgress { get; set; }

        /// <summary>
        /// Gets or sets the time, in <see cref="System.Environment.TickCount64"/> milliseconds, the session entered its current load stage.
        /// </summary>
        /// <value>The time the stage started.</value>
        public long StageSince { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the group stopped waiting for this session in the current waiting period,
        /// because it made no progress for too long.
        /// </summary>
        /// <value><c>true</c> if the group no longer waits for the session.</value>
        public bool WaitAbandoned { get; set; }

        /// <summary>
        /// Gets or sets how many seconds of media the session has buffered ahead of its position, or null when unknown.
        /// </summary>
        /// <value>The buffered seconds.</value>
        public double? BufferedSeconds { get; set; }

        /// <summary>
        /// Gets or sets how fast the session downloads the media, in bytes per second, or null when unknown.
        /// </summary>
        /// <value>The download rate.</value>
        public long? BytesPerSecond { get; set; }

        /// <summary>
        /// Gets or sets the last transcode position seen for the session, in ticks, to measure the transcode speed.
        /// </summary>
        /// <value>The transcode position.</value>
        public long? TranscodeSampleTicks { get; set; }

        /// <summary>
        /// Gets or sets when <see cref="TranscodeSampleTicks"/> was taken, in <see cref="System.Environment.TickCount64"/> milliseconds.
        /// </summary>
        /// <value>The sample time.</value>
        public long TranscodeSampleAt { get; set; }

        /// <summary>
        /// Gets or sets how fast the server transcodes for the session, as a multiple of real time, or null when unknown.
        /// </summary>
        /// <value>The transcode speed.</value>
        public double? TranscodeSpeed { get; set; }

        /// <summary>
        /// Gets or sets the latest position the server has transcoded to for the session, in ticks, or null when unknown.
        /// </summary>
        /// <value>The transcode position.</value>
        public long? TranscodePositionTicks { get; set; }

        /// <summary>
        /// Gets or sets the highest loading progress the session reported in its current stage.
        /// </summary>
        /// <value>The highest progress.</value>
        public double ProgressHighWater { get; set; }

        /// <summary>
        /// Gets or sets the most buffered seconds the session reported in its current stage.
        /// </summary>
        /// <value>The highest buffered seconds.</value>
        public double BufferedHighWater { get; set; }
    }
}
