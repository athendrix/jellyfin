#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.SyncPlay;
using MediaBrowser.Controller.SyncPlay.GroupStates;
using MediaBrowser.Controller.SyncPlay.PlaybackRequests;
using MediaBrowser.Controller.SyncPlay.Queue;
using MediaBrowser.Controller.SyncPlay.Requests;
using MediaBrowser.Model.SyncPlay;
using Microsoft.Extensions.Logging;

namespace Emby.Server.Implementations.SyncPlay
{
    /// <summary>
    /// Class Group.
    /// </summary>
    /// <remarks>
    /// Class is not thread-safe, external locking is required when accessing methods.
    /// </remarks>
    public class Group : IGroupStateContext
    {
        /// <summary>
        /// The default value of <see cref="GroupWaitTimeout"/>, in milliseconds.
        /// </summary>
        internal const long DefaultGroupWaitTimeout = 30000;

        /// <summary>
        /// The default value of <see cref="MaxGroupWait"/>, in milliseconds.
        /// </summary>
        internal const long DefaultMaxGroupWait = 15 * 60 * 1000;

        /// <summary>
        /// The minimum time, in milliseconds, between two wait-status updates that only report progress.
        /// </summary>
        private const long WaitStatusThrottle = 250;

        /// <summary>
        /// The logger.
        /// </summary>
        private readonly ILogger<Group> _logger;

        /// <summary>
        /// The logger factory.
        /// </summary>
        private readonly ILoggerFactory _loggerFactory;

        /// <summary>
        /// The user manager.
        /// </summary>
        private readonly IUserManager _userManager;

        /// <summary>
        /// The session manager.
        /// </summary>
        private readonly ISessionManager _sessionManager;

        /// <summary>
        /// The library manager.
        /// </summary>
        private readonly ILibraryManager _libraryManager;

        /// <summary>
        /// The participants, or members of the group.
        /// </summary>
        private readonly Dictionary<string, GroupMember> _participants = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The sessions of the participants, which only carry identifiers.
        /// </summary>
        private readonly Dictionary<string, SessionInfo> _participantSessions = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The internal group state.
        /// </summary>
        private IGroupState _state;

        /// <summary>
        /// The time, in <see cref="Environment.TickCount64"/> milliseconds, the current waiting period started.
        /// </summary>
        private long? _waitStartedAt;

        /// <summary>
        /// The UTC time the current waiting period started, reported to the clients.
        /// </summary>
        private DateTime? _waitStartedAtUtc;

        private string _lastWaitStatusStructure;

        private string _lastWaitStatusProgress;

        private long _lastWaitStatusSentAt;

        private bool _waitStatusPending;

        private Guid _runTimeCacheItemId;

        private long? _runTimeCacheTicks;

        /// <summary>
        /// Initializes a new instance of the <see cref="Group" /> class.
        /// </summary>
        /// <param name="loggerFactory">The logger factory.</param>
        /// <param name="userManager">The user manager.</param>
        /// <param name="sessionManager">The session manager.</param>
        /// <param name="libraryManager">The library manager.</param>
        public Group(
            ILoggerFactory loggerFactory,
            IUserManager userManager,
            ISessionManager sessionManager,
            ILibraryManager libraryManager)
        {
            _loggerFactory = loggerFactory;
            _userManager = userManager;
            _sessionManager = sessionManager;
            _libraryManager = libraryManager;
            _logger = loggerFactory.CreateLogger<Group>();

            _state = new IdleGroupState(loggerFactory);
        }

        /// <summary>
        /// Gets the default ping value used for sessions.
        /// </summary>
        /// <value>The default ping.</value>
        public long DefaultPing { get; } = 500;

        /// <summary>
        /// Gets the maximum ping, in milliseconds, accepted from a session.
        /// </summary>
        /// <remarks>
        /// Pings are reported by clients and are scaled into the delays used to schedule playback,
        /// so an unbounded value lets a single session push the whole group's resume point
        /// arbitrarily far out, or overflow the arithmetic entirely. Anything above this is not a
        /// usable measurement for synchronisation.
        /// </remarks>
        /// <value>The maximum ping.</value>
        public long MaxPing { get; } = 10000;

        /// <summary>
        /// Gets the maximum time offset error accepted for dates reported by clients, in milliseconds.
        /// </summary>
        /// <value>The maximum time offset error.</value>
        public long TimeSyncOffset { get; } = 2000;

        /// <summary>
        /// Gets the maximum offset error accepted for position reported by clients, in milliseconds.
        /// </summary>
        /// <value>The maximum offset error.</value>
        public long MaxPlaybackOffset { get; } = 500;

        /// <summary>
        /// Gets the maximum time, in milliseconds, the group waits for its members to report ready.
        /// </summary>
        /// <value>The group-wait timeout.</value>
        internal long GroupWaitTimeout { get; init; } = DefaultGroupWaitTimeout;

        /// <summary>
        /// Gets the <see cref="Environment.TickCount64"/> value at which the group gives up waiting
        /// for its members, or <c>null</c> when it is not waiting for anyone.
        /// </summary>
        /// <value>The group-wait deadline.</value>
        internal long? GroupWaitDeadline
        {
            get
            {
                if (_waitStartedAt is null)
                {
                    return null;
                }

                // The group waits for a member for as long as it makes measurable progress. Merely reporting is not
                // enough: a member stuck in the same place keeps reporting, and the group would wait for it forever.
                long? earliest = null;
                foreach (var member in _participants.Values)
                {
                    if (IsBlocking(member))
                    {
                        earliest = Math.Min(earliest ?? long.MaxValue, member.LastProgress + GroupWaitTimeout);
                    }
                }

                if (earliest is null)
                {
                    return null;
                }

                return Math.Min(earliest.Value, _waitStartedAt.Value + MaxGroupWait);
            }
        }

        /// <summary>
        /// Gets the longest time, in milliseconds, the group waits for its members, even when they keep reporting progress.
        /// </summary>
        /// <value>The maximum group wait.</value>
        internal long MaxGroupWait { get; init; } = DefaultMaxGroupWait;

        /// <summary>
        /// Gets the provider of the names shown for the members, if any.
        /// </summary>
        /// <value>The display name provider.</value>
        internal IUserDisplayNameProvider DisplayNames { get; init; }

        /// <summary>
        /// Gets the group identifier.
        /// </summary>
        /// <value>The group identifier.</value>
        public Guid GroupId { get; } = Guid.NewGuid();

        /// <summary>
        /// Gets the group name.
        /// </summary>
        /// <value>The group name.</value>
        public string GroupName { get; private set; }

        /// <summary>
        /// Gets the group identifier.
        /// </summary>
        /// <value>The group identifier.</value>
        public PlayQueueManager PlayQueue { get; } = new PlayQueueManager();

        /// <summary>
        /// Gets the runtime ticks of current playing item.
        /// </summary>
        /// <value>The runtime ticks of current playing item.</value>
        public long RunTimeTicks { get; private set; }

        /// <summary>
        /// Gets or sets the position ticks.
        /// </summary>
        /// <value>The position ticks.</value>
        public long PositionTicks { get; set; }

        /// <summary>
        /// Gets or sets the last activity.
        /// </summary>
        /// <value>The last activity.</value>
        public DateTime LastActivity { get; set; }

        /// <summary>
        /// Adds the session to the group.
        /// </summary>
        /// <param name="session">The session.</param>
        private void AddSession(SessionInfo session)
        {
            _participants.TryAdd(
                session.Id,
                new GroupMember(session, DisplayNames?.GetDisplayName(session.UserId))
                {
                    Ping = DefaultPing,
                    IsBuffering = false,
                    LastSeen = Environment.TickCount64,
                    LastProgress = Environment.TickCount64,
                    StageSince = Environment.TickCount64
                });

            _participantSessions[session.Id] = session;
        }

        /// <summary>
        /// Removes the session from the group.
        /// </summary>
        /// <param name="session">The session.</param>
        private void RemoveSession(SessionInfo session)
        {
            _participants.Remove(session.Id);
            _participantSessions.Remove(session.Id);
            UpdateWaitPeriod(false);
        }

        /// <summary>
        /// Filters sessions of this group.
        /// </summary>
        /// <param name="fromId">The current session identifier.</param>
        /// <param name="type">The filtering type.</param>
        /// <returns>The list of sessions matching the filter.</returns>
        private IEnumerable<string> FilterSessions(string fromId, SyncPlayBroadcastType type)
        {
            return type switch
            {
                SyncPlayBroadcastType.CurrentSession => new string[] { fromId },
                SyncPlayBroadcastType.AllGroup => _participants
                    .Values
                    .Select(member => member.SessionId),
                SyncPlayBroadcastType.AllExceptCurrentSession => _participants
                    .Values
                    .Select(member => member.SessionId)
                    .Where(sessionId => !sessionId.Equals(fromId, StringComparison.OrdinalIgnoreCase)),
                SyncPlayBroadcastType.AllReady => _participants
                    .Values
                    .Where(member => !member.IsBuffering)
                    .Select(member => member.SessionId),
                _ => Enumerable.Empty<string>()
            };
        }

        /// <summary>
        /// Checks if a given user can access all items of a given queue, that is,
        /// the user has the required minimum parental access and has access to all required folders.
        /// </summary>
        /// <param name="user">The user.</param>
        /// <param name="queue">The queue.</param>
        /// <returns><c>true</c> if the user can access all the items in the queue, <c>false</c> otherwise.</returns>
        private bool HasAccessToQueue(User user, IReadOnlyList<Guid> queue)
        {
            // Check if queue is empty.
            if (queue is null || queue.Count == 0)
            {
                return true;
            }

            foreach (var itemId in queue)
            {
                var item = _libraryManager.GetItemById(itemId);

                if (item is null || !item.IsVisibleStandalone(user))
                {
                    return false;
                }
            }

            return true;
        }

        private bool AllUsersHaveAccessToQueue(IReadOnlyList<Guid> queue)
        {
            // Check if queue is empty.
            if (queue is null || queue.Count == 0)
            {
                return true;
            }

            // Get list of users.
            var users = _participants
                .Values
                .Select(participant => _userManager.GetUserById(participant.UserId));

            // Find problematic users.
            var usersWithNoAccess = users.Where(user => !HasAccessToQueue(user, queue));

            // All users must be able to access the queue.
            return !usersWithNoAccess.Any();
        }

        /// <summary>
        /// Checks if the group is empty.
        /// </summary>
        /// <returns><c>true</c> if the group is empty, <c>false</c> otherwise.</returns>
        public bool IsGroupEmpty() => _participants.Count == 0;

        /// <summary>
        /// Initializes the group with the session's info.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <param name="request">The request.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public void CreateGroup(SessionInfo session, NewGroupRequest request, CancellationToken cancellationToken)
        {
            GroupName = request.GroupName;
            AddSession(session);

            var sessionIsPlayingAnItem = session.FullNowPlayingItem is not null;

            RestartCurrentItem();

            if (sessionIsPlayingAnItem)
            {
                var playlist = session.NowPlayingQueue.Select(item => item.Id).ToList();
                PlayQueue.Reset();
                PlayQueue.SetPlaylist(playlist);
                PlayQueue.SetPlayingItemById(session.FullNowPlayingItem.Id);
                RunTimeTicks = session.FullNowPlayingItem.RunTimeTicks ?? 0;
                PositionTicks = session.PlayState.PositionTicks ?? 0;

                // Maintain playstate.
                var waitingState = new WaitingGroupState(_loggerFactory)
                {
                    ResumePlaying = !session.PlayState.IsPaused
                };
                SetState(waitingState);
            }

            var updateSession = new SyncPlayGroupJoinedUpdate(GroupId, GetInfo());
            SendGroupUpdate(session, SyncPlayBroadcastType.CurrentSession, updateSession, cancellationToken);

            _state.SessionJoined(this, _state.Type, session, cancellationToken);
            PublishWaitStatus(true, cancellationToken);

            _logger.LogInformation("Session {SessionId} created group {GroupId}.", session.Id, GroupId.ToString());
        }

        /// <summary>
        /// Adds the session to the group.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <param name="request">The request.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public void SessionJoin(SessionInfo session, JoinGroupRequest request, CancellationToken cancellationToken)
        {
            AddSession(session);

            var updateSession = new SyncPlayGroupJoinedUpdate(GroupId, GetInfo());
            SendGroupUpdate(session, SyncPlayBroadcastType.CurrentSession, updateSession, cancellationToken);

            var updateOthers = new SyncPlayUserJoinedUpdate(GroupId, _participants[session.Id].UserName);
            SendGroupUpdate(session, SyncPlayBroadcastType.AllExceptCurrentSession, updateOthers, cancellationToken);

            _state.SessionJoined(this, _state.Type, session, cancellationToken);
            PublishWaitStatus(true, cancellationToken);

            _logger.LogInformation("Session {SessionId} joined group {GroupId}.", session.Id, GroupId.ToString());
        }

        /// <summary>
        /// Removes the session from the group.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <param name="request">The request.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public void SessionLeave(SessionInfo session, LeaveGroupRequest request, CancellationToken cancellationToken)
        {
            var shownName = _participants.TryGetValue(session.Id, out var leaving) ? leaving.UserName : session.UserName;

            _state.SessionLeaving(this, _state.Type, session, cancellationToken);

            RemoveSession(session);

            var updateSession = new SyncPlayGroupLeftUpdate(GroupId, GroupId.ToString());
            SendGroupUpdate(session, SyncPlayBroadcastType.CurrentSession, updateSession, cancellationToken);

            var updateOthers = new SyncPlayUserLeftUpdate(GroupId, shownName);
            SendGroupUpdate(session, SyncPlayBroadcastType.AllExceptCurrentSession, updateOthers, cancellationToken);
            PublishWaitStatus(true, cancellationToken);

            _logger.LogInformation("Session {SessionId} left group {GroupId}.", session.Id, GroupId.ToString());
        }

        /// <summary>
        /// Handles the requested action by the session.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <param name="request">The requested action.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public void HandleRequest(SessionInfo session, IGroupPlaybackRequest request, CancellationToken cancellationToken)
        {
            // The server's job is to maintain a consistent state for clients to reference
            // and notify clients of state changes. The actual syncing of media playback
            // happens client side. Clients are aware of the server's time and use it to sync.
            if (request.Action is PlaybackRequestType.Ping or PlaybackRequestType.LoadProgress)
            {
                // These arrive every few seconds from every member and do not change the group state.
                _logger.LogDebug("Session {SessionId} requested {RequestType} in group {GroupId} that is {StateType}.", session.Id, request.Action, GroupId.ToString(), _state.Type);
            }
            else
            {
                _logger.LogInformation("Session {SessionId} requested {RequestType} in group {GroupId} that is {StateType}.", session.Id, request.Action, GroupId.ToString(), _state.Type);
            }

            // Apply requested changes to this group given its current state.
            // Every request has a slightly different outcome depending on the group's state.
            // There are currently four different group states that accomplish different goals:
            // - Idle: in this state no media is playing and clients should be idle (playback is stopped).
            // - Waiting: in this state the group is waiting for all the clients to be ready to start the playback,
            //      that is, they've either finished loading the media for the first time or they've finished buffering.
            //      Once all clients report to be ready the group's state can change to Playing or Paused.
            // - Playing: clients have some media loaded and playback is unpaused.
            // - Paused: clients have some media loaded but playback is currently paused.
            request.Apply(this, _state, session, cancellationToken);

            // Let every member see who the group is waiting for.
            PublishWaitStatus(false, cancellationToken);
        }

        /// <summary>
        /// Gets the info about the group for the clients.
        /// </summary>
        /// <returns>The group info for the clients.</returns>
        public GroupInfoDto GetInfo()
        {
            var participants = _participants.Values.Select(session => session.UserName).Distinct().ToList();
            return new GroupInfoDto(GroupId, GroupName, _state.Type, participants, DateTime.UtcNow);
        }

        /// <summary>
        /// Checks if a user has access to all content in the play queue.
        /// </summary>
        /// <param name="user">The user.</param>
        /// <returns><c>true</c> if the user can access the play queue; <c>false</c> otherwise.</returns>
        public bool HasAccessToPlayQueue(User user)
        {
            var items = PlayQueue.GetPlaylist().Select(item => item.ItemId).ToList();
            return HasAccessToQueue(user, items);
        }

        /// <inheritdoc />
        public void SetIgnoreGroupWait(SessionInfo session, bool ignoreGroupWait)
        {
            if (_participants.TryGetValue(session.Id, out GroupMember value))
            {
                value.IgnoreGroupWait = ignoreGroupWait;
                value.LastSeen = Environment.TickCount64;
            }

            UpdateWaitPeriod(false);
        }

        /// <inheritdoc />
        public void SetState(IGroupState state)
        {
            _logger.LogInformation("Group {GroupId} switching from {FromStateType} to {ToStateType}.", GroupId.ToString(), _state.Type, state.Type);
            _state = state;

            if (state.Type != GroupStateType.Waiting)
            {
                _waitStartedAt = null;
                _waitStartedAtUtc = null;
            }
        }

        /// <inheritdoc />
        public Task SendGroupUpdate<T>(SessionInfo from, SyncPlayBroadcastType type, GroupUpdate<T> message, CancellationToken cancellationToken)
        {
            IEnumerable<Task> GetTasks()
            {
                foreach (var sessionId in FilterSessions(from.Id, type))
                {
                    yield return _sessionManager.SendSyncPlayGroupUpdate(sessionId, message, cancellationToken);
                }
            }

            return Task.WhenAll(GetTasks());
        }

        /// <inheritdoc />
        public Task SendCommand(SessionInfo from, SyncPlayBroadcastType type, SendCommand message, CancellationToken cancellationToken)
        {
            IEnumerable<Task> GetTasks()
            {
                foreach (var sessionId in FilterSessions(from.Id, type))
                {
                    yield return _sessionManager.SendSyncPlayCommand(sessionId, message, cancellationToken);
                }
            }

            return Task.WhenAll(GetTasks());
        }

        /// <inheritdoc />
        public SendCommand NewSyncPlayCommand(SendCommandType type)
        {
            return new SendCommand(
                GroupId,
                PlayQueue.GetPlayingItemPlaylistId(),
                LastActivity,
                type,
                PositionTicks,
                DateTime.UtcNow);
        }

        /// <inheritdoc />
        public long SanitizePositionTicks(long? positionTicks)
        {
            var ticks = positionTicks ?? 0;
            return Math.Clamp(ticks, 0, RunTimeTicks);
        }

        /// <inheritdoc />
        public void UpdatePing(SessionInfo session, long ping)
        {
            if (_participants.TryGetValue(session.Id, out GroupMember value))
            {
                value.Ping = Math.Clamp(ping, 0, MaxPing);
            }
        }

        /// <inheritdoc />
        public void UpdateLoadProgress(SessionInfo session, LoadProgressGroupRequest report)
        {
            ArgumentNullException.ThrowIfNull(report);

            if (!_participants.TryGetValue(session.Id, out GroupMember member))
            {
                return;
            }

            // A report about another item is left over from before the queue changed.
            if (!report.PlaylistItemId.Equals(PlayQueue.GetPlayingItemPlaylistId()))
            {
                return;
            }

            var now = Environment.TickCount64;
            member.LastSeen = now;

            // Readiness is decided by the ready and buffering requests, progress only describes the way there.
            var stage = report.Stage;
            if (!member.IsBuffering || stage == GroupMemberLoadStage.Ready || !Enum.IsDefined(stage))
            {
                return;
            }

            if (member.LoadStage != stage)
            {
                member.LoadStage = stage;
                StartStage(member, now);
            }

            var progress = report.Progress;
            member.LoadProgress = progress is null || !double.IsFinite(progress.Value)
                ? null
                : Math.Clamp(progress.Value, 0, 1);
            if (member.LoadProgress > member.ProgressHighWater + 0.005)
            {
                member.ProgressHighWater = member.LoadProgress.Value;
                member.LastProgress = now;
            }

            var buffered = report.BufferedSeconds;
            member.BufferedSeconds = buffered is null || !double.IsFinite(buffered.Value)
                ? null
                : Math.Clamp(buffered.Value, 0, 24 * 3600);
            if (member.BufferedSeconds > member.BufferedHighWater + 0.25)
            {
                member.BufferedHighWater = member.BufferedSeconds.Value;
                member.LastProgress = now;
            }

            member.BytesPerSecond = report.BytesPerSecond is > 0 ? report.BytesPerSecond : null;
            if (member.BytesPerSecond is not null)
            {
                // Data is arriving: the member is moving forward even when its player cannot say how far.
                member.LastProgress = now;
            }

            SampleTranscode(member, now);
        }

        /// <inheritdoc />
        public long GetHighestPing()
        {
            long max = long.MinValue;
            foreach (var session in _participants.Values)
            {
                max = Math.Max(max, session.Ping);
            }

            // A group with no participants has no ping to report. Returning long.MinValue would
            // overflow the callers that scale this value into ticks, so fall back to the default.
            return max == long.MinValue ? DefaultPing : max;
        }

        /// <inheritdoc />
        public void SetBuffering(SessionInfo session, bool isBuffering)
        {
            if (_participants.TryGetValue(session.Id, out GroupMember value))
            {
                var now = Environment.TickCount64;
                var wasBuffering = value.IsBuffering;
                value.IsBuffering = isBuffering;
                value.LastSeen = now;
                if (isBuffering)
                {
                    if (value.LoadStage is GroupMemberLoadStage.Ready or GroupMemberLoadStage.Unknown)
                    {
                        value.LoadStage = GroupMemberLoadStage.Buffering;
                        value.LoadProgress = null;
                    }

                    // Only starting to buffer counts as progress. A member that the group keeps correcting stays buffering,
                    // and must not keep the group waiting by going round in circles.
                    if (!wasBuffering)
                    {
                        StartStage(value, now);
                    }
                }
                else
                {
                    value.LoadStage = GroupMemberLoadStage.Ready;
                    value.LoadProgress = 1;
                    value.WaitAbandoned = false;
                }
            }

            UpdateWaitPeriod(false);
        }

        /// <inheritdoc />
        public void SetAllBuffering(bool isBuffering)
        {
            var now = Environment.TickCount64;
            foreach (var session in _participants.Values)
            {
                session.IsBuffering = isBuffering;
                session.LastSeen = now;
                session.LoadStage = isBuffering ? GroupMemberLoadStage.Loading : GroupMemberLoadStage.Ready;
                session.LoadProgress = isBuffering ? null : 1;
                session.WaitAbandoned = false;
                StartStage(session, now);
            }

            // Resetting the status of every session starts a new waiting period.
            UpdateWaitPeriod(isBuffering);
        }

        /// <inheritdoc />
        public bool IsBuffering()
        {
            foreach (var session in _participants.Values)
            {
                if (IsBlocking(session))
                {
                    return true;
                }
            }

            return false;
        }

        /// <inheritdoc />
        public bool SetPlayQueue(IReadOnlyList<Guid> playQueue, int playingItemPosition, long startPositionTicks)
        {
            // Ignore on empty queue or invalid item position.
            if (playQueue.Count == 0 || playingItemPosition >= playQueue.Count || playingItemPosition < 0)
            {
                return false;
            }

            // Check if participants can access the new playing queue.
            if (!AllUsersHaveAccessToQueue(playQueue))
            {
                return false;
            }

            PlayQueue.Reset();
            PlayQueue.SetPlaylist(playQueue);
            PlayQueue.SetPlayingItemByIndex(playingItemPosition);
            var item = _libraryManager.GetItemById(PlayQueue.GetPlayingItemId());
            RunTimeTicks = item.RunTimeTicks ?? 0;
            PositionTicks = startPositionTicks;
            LastActivity = DateTime.UtcNow;

            return true;
        }

        /// <inheritdoc />
        public bool SetPlayingItem(Guid playlistItemId)
        {
            var itemFound = PlayQueue.SetPlayingItemByPlaylistId(playlistItemId);

            if (itemFound)
            {
                var item = _libraryManager.GetItemById(PlayQueue.GetPlayingItemId());
                RunTimeTicks = item.RunTimeTicks ?? 0;
            }
            else
            {
                RunTimeTicks = 0;
            }

            RestartCurrentItem();

            return itemFound;
        }

        /// <inheritdoc />
        public void ClearPlayQueue(bool clearPlayingItem)
        {
            PlayQueue.ClearPlaylist(clearPlayingItem);
            if (clearPlayingItem)
            {
                RestartCurrentItem();
            }
        }

        /// <inheritdoc />
        public bool RemoveFromPlayQueue(IReadOnlyList<Guid> playlistItemIds)
        {
            var playingItemRemoved = PlayQueue.RemoveFromPlaylist(playlistItemIds);
            if (playingItemRemoved)
            {
                var itemId = PlayQueue.GetPlayingItemId();
                if (!itemId.IsEmpty())
                {
                    var item = _libraryManager.GetItemById(itemId);
                    RunTimeTicks = item.RunTimeTicks ?? 0;
                }
                else
                {
                    RunTimeTicks = 0;
                }

                RestartCurrentItem();
            }

            return playingItemRemoved;
        }

        /// <inheritdoc />
        public bool MoveItemInPlayQueue(Guid playlistItemId, int newIndex)
        {
            return PlayQueue.MovePlaylistItem(playlistItemId, newIndex);
        }

        /// <inheritdoc />
        public bool AddToPlayQueue(IReadOnlyList<Guid> newItems, GroupQueueMode mode)
        {
            // Ignore on empty list.
            if (newItems.Count == 0)
            {
                return false;
            }

            // Check if participants can access the new playing queue.
            if (!AllUsersHaveAccessToQueue(newItems))
            {
                return false;
            }

            if (mode.Equals(GroupQueueMode.QueueNext))
            {
                PlayQueue.QueueNext(newItems);
            }
            else
            {
                PlayQueue.Queue(newItems);
            }

            return true;
        }

        /// <inheritdoc />
        public void RestartCurrentItem()
        {
            PositionTicks = 0;
            LastActivity = DateTime.UtcNow;
        }

        /// <inheritdoc />
        public bool NextItemInQueue()
        {
            var update = PlayQueue.Next();
            if (update)
            {
                var item = _libraryManager.GetItemById(PlayQueue.GetPlayingItemId());
                RunTimeTicks = item.RunTimeTicks ?? 0;
                RestartCurrentItem();
                return true;
            }

            return false;
        }

        /// <inheritdoc />
        public bool PreviousItemInQueue()
        {
            var update = PlayQueue.Previous();
            if (update)
            {
                var item = _libraryManager.GetItemById(PlayQueue.GetPlayingItemId());
                RunTimeTicks = item.RunTimeTicks ?? 0;
                RestartCurrentItem();
                return true;
            }

            return false;
        }

        /// <inheritdoc />
        public void SetRepeatMode(GroupRepeatMode mode)
        {
            PlayQueue.SetRepeatMode(mode);
        }

        /// <inheritdoc />
        public void SetShuffleMode(GroupShuffleMode mode)
        {
            PlayQueue.SetShuffleMode(mode);
        }

        /// <inheritdoc />
        public PlayQueueUpdate GetPlayQueueUpdate(PlayQueueUpdateReason reason)
        {
            var startPositionTicks = PositionTicks;
            var isPlaying = _state.Type.Equals(GroupStateType.Playing);

            if (isPlaying)
            {
                var currentTime = DateTime.UtcNow;
                var elapsedTime = currentTime - LastActivity;
                // Elapsed time is negative if event happens
                // during the delay added to account for latency.
                // In this phase clients haven't started the playback yet.
                // In other words, LastActivity is in the future,
                // when playback unpause is supposed to happen.
                // Adjust ticks only if playback actually started.
                startPositionTicks += Math.Max(elapsedTime.Ticks, 0);
            }

            return new PlayQueueUpdate(
                reason,
                PlayQueue.LastChange,
                PlayQueue.GetPlaylist(),
                PlayQueue.PlayingItemIndex,
                startPositionTicks,
                isPlaying,
                PlayQueue.ShuffleMode,
                PlayQueue.RepeatMode);
        }

        /// <summary>
        /// Stops waiting for the members that have not reported ready and lets the rest of the
        /// group carry on. Does nothing until <see cref="GroupWaitDeadline"/> has passed, that is until every member the group
        /// waits for has stopped reporting progress, or the group has waited for <see cref="MaxGroupWait"/>.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        internal void HandleGroupWaitTimeout(CancellationToken cancellationToken)
        {
            // Progress reports are throttled, so flush the last one that was held back.
            if (_waitStatusPending)
            {
                PublishWaitStatus(false, cancellationToken);
            }

            var now = Environment.TickCount64;
            foreach (var member in _participants.Values.Where(IsBlocking))
            {
                // The server transcoding further for a member is progress too, even between its reports.
                SampleTranscode(member, now);
            }

            var deadline = GroupWaitDeadline;
            if (deadline is null || deadline > now)
            {
                return;
            }

            if (_state is not WaitingGroupState waitingState)
            {
                _waitStartedAt = null;
                _waitStartedAtUtc = null;
                return;
            }

            // Give up on the members that stopped making progress (or on everyone, past the maximum wait),
            // and keep waiting for the others for as long as they move forward.
            var waitedFor = now - (_waitStartedAt ?? now);
            var waitedTooLong = waitedFor >= MaxGroupWait;
            var expired = _participants.Values
                .Where(member => IsBlocking(member) && (waitedTooLong || member.LastProgress + GroupWaitTimeout <= now))
                .ToList();
            if (expired.Count == 0)
            {
                return;
            }

            foreach (var member in expired)
            {
                member.WaitAbandoned = true;
                _logger.LogWarning(
                    "Group {GroupId} stops waiting for session {SessionId}: it is {Stage} and made no progress for {Stalled} ms.",
                    GroupId.ToString(),
                    member.SessionId,
                    member.LoadStage,
                    now - member.LastProgress);
            }

            if (IsBuffering())
            {
                PublishWaitStatus(true, cancellationToken);
                return;
            }

            _waitStartedAt = null;
            _waitStartedAtUtc = null;

            if (!_participantSessions.TryGetValue(expired[0].SessionId, out var session))
            {
                return;
            }

            _logger.LogWarning(
                "Group {GroupId} waited {Waited} ms and carries on without session(s) {SessionIds}.",
                GroupId.ToString(),
                waitedFor,
                string.Join(", ", expired.Select(member => member.SessionId)));

            if (waitingState.ResumePlaying)
            {
                // An unpause request in the waiting state means "start now, ignoring the sessions
                // that are not ready".
                var unpauseRequest = new UnpauseGroupRequest();
                waitingState.HandleRequest(unpauseRequest, this, GroupStateType.Waiting, session, cancellationToken);
                PublishWaitStatus(true, cancellationToken);
                return;
            }

            // The members have been paused for the whole waiting period, so the playback position
            // stays where the wait started.
            SetAllBuffering(false);
            SetState(new PausedGroupState(_loggerFactory));

            var command = NewSyncPlayCommand(SendCommandType.Pause);
            SendCommand(session, SyncPlayBroadcastType.AllGroup, command, cancellationToken);

            var stateUpdate = new GroupStateUpdate(GroupStateType.Paused, PlaybackRequestType.Pause);
            var update = new SyncPlayStateUpdate(GroupId, stateUpdate);
            SendGroupUpdate(session, SyncPlayBroadcastType.AllGroup, update, cancellationToken);
            PublishWaitStatus(true, cancellationToken);
        }

        /// <summary>
        /// Sends the current state of the group to a member that reconnected, which may have missed updates.
        /// </summary>
        /// <param name="session">The session, as it is after reconnecting.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        internal void ResyncSession(SessionInfo session, CancellationToken cancellationToken)
        {
            if (!_participants.TryGetValue(session.Id, out var member))
            {
                return;
            }

            // A reconnected session is a new SessionInfo with the same id.
            _participantSessions[session.Id] = session;
            member.LastSeen = Environment.TickCount64;

            // Re-enables SyncPlay on a client that gave up on the group while disconnected; ignored by one that did not.
            var joined = new SyncPlayGroupJoinedUpdate(GroupId, GetInfo());
            SendGroupUpdate(session, SyncPlayBroadcastType.CurrentSession, joined, cancellationToken);

            if (PlayQueue.GetPlaylist().Count > 0)
            {
                // Clients ignore a queue they already have, and pick up one that changed while they were away.
                var playQueueUpdate = GetPlayQueueUpdate(PlayQueueUpdateReason.NewPlaylist);
                SendGroupUpdate(session, SyncPlayBroadcastType.CurrentSession, new SyncPlayPlayQueueUpdate(GroupId, playQueueUpdate), cancellationToken);
            }

            switch (_state.Type)
            {
                case GroupStateType.Playing:
                    SendCommand(session, SyncPlayBroadcastType.CurrentSession, NewSyncPlayCommand(SendCommandType.Unpause), cancellationToken);
                    break;
                case GroupStateType.Paused:
                    SendCommand(session, SyncPlayBroadcastType.CurrentSession, NewSyncPlayCommand(SendCommandType.Pause), cancellationToken);
                    break;
                default:
                    // Waiting: the group waits for the session's ready request. Idle: nothing is playing.
                    break;
            }

            PublishWaitStatus(true, cancellationToken);
        }

        /// <summary>
        /// Starts, keeps or ends the current waiting period.
        /// </summary>
        /// <param name="startNewWaitingPeriod">Whether every member has just been reset, starting a new waiting period.</param>
        private void UpdateWaitPeriod(bool startNewWaitingPeriod)
        {
            if (_state.Type != GroupStateType.Waiting || !IsBuffering())
            {
                _waitStartedAt = null;
                _waitStartedAtUtc = null;
                return;
            }

            if (_waitStartedAt is null || startNewWaitingPeriod)
            {
                var now = Environment.TickCount64;
                _waitStartedAt = now;
                _waitStartedAtUtc = DateTime.UtcNow;

                // Giving up on a member lasts for one waiting period, and everyone starts the new one with a clean slate.
                foreach (var member in _participants.Values)
                {
                    member.WaitAbandoned = false;
                    if (member.IsBuffering)
                    {
                        member.LastProgress = Math.Max(member.LastProgress, now);
                    }
                }
            }
        }

        /// <summary>
        /// Builds the wait status of the group.
        /// </summary>
        /// <returns>The wait status.</returns>
        internal GroupWaitStatusDto GetWaitStatus()
        {
            var now = Environment.TickCount64;
            var isWaiting = _state.Type == GroupStateType.Waiting;
            var members = _participants.Values
                .Select(member => BuildMemberStatus(member, isWaiting, now))
                .ToList();

            return new GroupWaitStatusDto(_state.Type, isWaiting ? _waitStartedAtUtc : null, members);
        }

        /// <summary>
        /// Whether the group waits for a member before it plays.
        /// </summary>
        /// <param name="member">The member.</param>
        /// <returns><c>true</c> if the group waits for the member.</returns>
        private static bool IsBlocking(GroupMember member)
            => member.IsBuffering && !member.IgnoreGroupWait && !member.WaitAbandoned;

        /// <summary>
        /// Rounds a download rate to two significant digits, so that small changes do not cause updates.
        /// </summary>
        /// <param name="rate">The rate.</param>
        /// <returns>The rounded rate.</returns>
        private static long? RoundRate(long? rate)
        {
            if (rate is not > 0)
            {
                return null;
            }

            var scale = (long)Math.Pow(10, Math.Max(0, Math.Floor(Math.Log10(rate.Value)) - 1));
            return rate.Value / scale * scale;
        }

        /// <summary>
        /// Records that a member entered a new load stage, which counts as progress.
        /// </summary>
        /// <param name="member">The member.</param>
        /// <param name="now">The current time, in <see cref="Environment.TickCount64"/> milliseconds.</param>
        private static void StartStage(GroupMember member, long now)
        {
            member.StageSince = now;
            member.LastProgress = now;
            member.ProgressHighWater = 0;
            member.BufferedHighWater = 0;
            member.BufferedSeconds = null;
            member.BytesPerSecond = null;
        }

        /// <summary>
        /// Gets the run time of the playing item, in ticks.
        /// </summary>
        /// <returns>The run time, or null when unknown.</returns>
        private long? GetPlayingRunTimeTicks()
        {
            var itemId = PlayQueue.GetPlayingItemId();
            if (itemId.IsEmpty())
            {
                return null;
            }

            if (!_runTimeCacheItemId.Equals(itemId))
            {
                _runTimeCacheItemId = itemId;
                _runTimeCacheTicks = _libraryManager.GetItemById(itemId)?.RunTimeTicks;
            }

            return _runTimeCacheTicks is > 0 ? _runTimeCacheTicks : null;
        }

        /// <summary>
        /// Reads how far the server has transcoded for a member, which tells whether a slow member waits for the server.
        /// </summary>
        /// <param name="member">The member.</param>
        /// <param name="now">The current time, in <see cref="Environment.TickCount64"/> milliseconds.</param>
        private void SampleTranscode(GroupMember member, long now)
        {
            var info = _participantSessions.TryGetValue(member.SessionId, out var session) ? session.TranscodingInfo : null;
            var runTimeTicks = GetPlayingRunTimeTicks();
            if (info?.CompletionPercentage is not { } percent || !double.IsFinite(percent) || runTimeTicks is null)
            {
                member.TranscodePositionTicks = null;
                member.TranscodeSampleTicks = null;
                member.TranscodeSpeed = null;
                return;
            }

            var position = (long)(runTimeTicks.Value * Math.Clamp(percent, 0, 100) / 100);
            var previous = member.TranscodePositionTicks;
            member.TranscodePositionTicks = position;

            if (member.TranscodeSampleTicks is null || position < member.TranscodeSampleTicks)
            {
                // A first sample, or a new transcode that started further back.
                member.TranscodeSampleTicks = position;
                member.TranscodeSampleAt = now;
                member.TranscodeSpeed = null;
                return;
            }

            if (previous is not null && position > previous)
            {
                member.LastProgress = now;
            }

            var elapsed = now - member.TranscodeSampleAt;
            if (elapsed >= 2000)
            {
                member.TranscodeSpeed = (double)(position - member.TranscodeSampleTicks.Value) / TimeSpan.TicksPerMillisecond / elapsed;
                member.TranscodeSampleTicks = position;
                member.TranscodeSampleAt = now;
            }
        }

        /// <summary>
        /// Builds the status of one member.
        /// </summary>
        /// <param name="member">The member.</param>
        /// <param name="isWaiting">Whether the group is waiting.</param>
        /// <param name="now">The current time, in <see cref="Environment.TickCount64"/> milliseconds.</param>
        /// <returns>The status.</returns>
        private GroupMemberStatusDto BuildMemberStatus(GroupMember member, bool isWaiting, long now)
        {
            var loading = isWaiting && member.IsBuffering;
            var blocking = isWaiting && IsBlocking(member);
            var info = loading && _participantSessions.TryGetValue(member.SessionId, out var session) ? session.TranscodingInfo : null;

            double? giveUpIn = null;
            if (blocking)
            {
                var deadline = member.LastProgress + GroupWaitTimeout;
                if (_waitStartedAt is not null)
                {
                    deadline = Math.Min(deadline, _waitStartedAt.Value + MaxGroupWait);
                }

                giveUpIn = Math.Max(0, deadline - now) / 1000.0;
            }

            return new GroupMemberStatusDto(
                member.UserName,
                // The device name is chosen by the client; keep it short.
                member.DeviceName is { Length: > 64 } ? member.DeviceName[..64] : member.DeviceName,
                !member.IsBuffering,
                member.IgnoreGroupWait,
                member.IsBuffering ? member.LoadStage : GroupMemberLoadStage.Ready,
                member.IsBuffering ? member.LoadProgress : 1,
                blocking && now - member.LastSeen > GroupWaitTimeout / 2)
            {
                SecondsInStage = loading ? Math.Max(0, now - member.StageSince) / 1000.0 : null,
                SecondsSinceProgress = loading ? Math.Max(0, now - member.LastProgress) / 1000.0 : null,
                SecondsUntilGiveUp = giveUpIn,
                IsAbandoned = loading && member.WaitAbandoned,
                BufferedSeconds = loading ? member.BufferedSeconds : null,
                BytesPerSecond = loading ? member.BytesPerSecond : null,
                IsTranscodingVideo = info is null ? null : !info.IsVideoDirect,
                TranscodeSpeed = info is null ? null : member.TranscodeSpeed,
                TranscodedAheadSeconds = info is null || member.TranscodePositionTicks is null
                    ? null
                    : (double)(member.TranscodePositionTicks.Value - PositionTicks) / TimeSpan.TicksPerSecond
            };
        }

        /// <summary>
        /// Sends the wait status to every member, when it changed.
        /// </summary>
        /// <param name="force">Whether to skip the throttle that applies to progress-only changes.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        private void PublishWaitStatus(bool force, CancellationToken cancellationToken)
        {
            if (_participants.Count == 0)
            {
                _waitStatusPending = false;
                return;
            }

            var status = GetWaitStatus();

            // Who is ready changes what members should show, so it goes out right away;
            // progress alone changes often and is throttled.
            var structure = string.Join(
                '|',
                status.Members.Select(m => $"{m.UserName}/{m.DeviceName}/{m.IsReady}/{m.IsIgnoringWait}/{m.IsStalled}/{m.IsAbandoned}/{m.IsTranscodingVideo}"))
                + "|" + status.State + "|" + status.WaitingSince?.Ticks;
            var progress = string.Join(
                '|',
                _participants.Values.Select(m => string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{m.LoadStage}/{m.LoadProgress:0.00}/{m.BufferedSeconds:0.0}/{RoundRate(m.BytesPerSecond)}/{m.TranscodeSpeed:0.0}/{m.TranscodePositionTicks / TimeSpan.TicksPerSecond}/{m.LastProgress}/{m.StageSince}")));

            var structureChanged = !string.Equals(structure, _lastWaitStatusStructure, StringComparison.Ordinal);
            var progressChanged = !string.Equals(progress, _lastWaitStatusProgress, StringComparison.Ordinal);
            if (!structureChanged && !progressChanged)
            {
                _waitStatusPending = false;
                return;
            }

            var now = Environment.TickCount64;
            if (!force && !structureChanged && now - _lastWaitStatusSentAt < WaitStatusThrottle)
            {
                _waitStatusPending = true;
                return;
            }

            _lastWaitStatusStructure = structure;
            _lastWaitStatusProgress = progress;
            _lastWaitStatusSentAt = now;
            _waitStatusPending = false;

            var update = new SyncPlayWaitStatusUpdate(GroupId, status);
            foreach (var sessionId in _participants.Keys.ToList())
            {
                _sessionManager.SendSyncPlayGroupUpdate(sessionId, update, cancellationToken);
            }
        }
    }
}
