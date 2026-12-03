using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.SyncPlay.GroupStates;
using MediaBrowser.Controller.SyncPlay.PlaybackRequests;
using MediaBrowser.Controller.SyncPlay.Requests;
using MediaBrowser.Model.SyncPlay;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using SyncPlayGroup = Emby.Server.Implementations.SyncPlay.Group;

namespace Jellyfin.Server.Implementations.Tests.SyncPlay;

public class WaitingGroupStateTests
{
    [Fact]
    public void Ready_PlayingSessionReportsPositionFromBeforeSeek_IsCorrected()
    {
        var harness = new GroupHarness();
        var group = harness.Group;

        group.PositionTicks = TimeSpan.FromMinutes(10).Ticks;
        group.LastActivity = DateTime.UtcNow;

        var state = new WaitingGroupState(NullLoggerFactory.Instance) { ResumePlaying = true };

        // One member seeks half an hour in.
        state.HandleRequest(
            new SeekGroupRequest(TimeSpan.FromMinutes(40).Ticks),
            group,
            GroupStateType.Playing,
            harness.Second,
            CancellationToken.None);

        harness.Commands.Clear();

        // The other member has not applied the seek yet and reports the old position, still playing.
        state.HandleRequest(
            new ReadyGroupRequest(DateTime.UtcNow, TimeSpan.FromMinutes(10).Ticks, true, harness.PlaylistItemId),
            group,
            GroupStateType.Waiting,
            harness.First,
            CancellationToken.None);

        // It must be seeked into position, not accepted as ready and handed a pause command
        // scheduled the length of the seek into the future.
        Assert.Contains(harness.Commands, c => c.Command == SendCommandType.Seek);
        Assert.DoesNotContain(harness.Commands, c => c.Command == SendCommandType.Pause);
        Assert.True(group.IsBuffering(), "session should still be considered buffering");
    }

    [Fact]
    public void Ready_PlayingSessionRecoveringFromALongStall_IsNotSeeked()
    {
        var harness = new GroupHarness();
        var group = harness.Group;

        group.PositionTicks = TimeSpan.FromMinutes(10).Ticks;
        group.LastActivity = DateTime.UtcNow;

        var state = new WaitingGroupState(NullLoggerFactory.Instance) { ResumePlaying = true };

        // The session reports it is buffering. No seek happens, so the group position stays put.
        state.HandleRequest(
            new BufferGroupRequest(DateTime.UtcNow, group.PositionTicks, true, harness.PlaylistItemId),
            group,
            GroupStateType.Playing,
            harness.First,
            CancellationToken.None);

        harness.Commands.Clear();

        // It recovers 45 seconds later, still behind, and must be waited for rather than seeked
        // forward past content it already buffered.
        var behind = group.PositionTicks - TimeSpan.FromSeconds(45).Ticks;
        state.HandleRequest(
            new ReadyGroupRequest(DateTime.UtcNow, behind, true, harness.PlaylistItemId),
            group,
            GroupStateType.Waiting,
            harness.First,
            CancellationToken.None);

        Assert.DoesNotContain(harness.Commands, c => c.Command == SendCommandType.Seek);
    }

    [Fact]
    public void Ready_PlayingSessionSlightlyBehindGroup_IsStillTreatedAsCatchingUp()
    {
        var harness = new GroupHarness();
        var group = harness.Group;

        // A session that is a couple of seconds behind is genuinely recovering, and the group
        // is expected to wait for it rather than seek it around.
        group.PositionTicks = TimeSpan.FromMinutes(30).Ticks;
        group.LastActivity = DateTime.UtcNow;
        group.SetBuffering(harness.First, true);
        group.SetBuffering(harness.Second, true);

        var state = new WaitingGroupState(NullLoggerFactory.Instance) { ResumePlaying = true };
        harness.Commands.Clear();

        var clientPosition = group.PositionTicks - TimeSpan.FromSeconds(2).Ticks;
        state.HandleRequest(
            new ReadyGroupRequest(DateTime.UtcNow, clientPosition, true, harness.PlaylistItemId),
            group,
            GroupStateType.Waiting,
            harness.First,
            CancellationToken.None);

        Assert.DoesNotContain(harness.Commands, c => c.Command == SendCommandType.Seek);
        Assert.Contains(harness.Commands, c => c.Command == SendCommandType.Pause);
    }

    [Fact]
    public void Ready_PausedSessionOutOfPosition_IsStillCorrected()
    {
        var harness = new GroupHarness();
        var group = harness.Group;

        group.PositionTicks = TimeSpan.FromMinutes(30).Ticks;
        group.LastActivity = DateTime.UtcNow;
        group.SetBuffering(harness.First, true);
        group.SetBuffering(harness.Second, true);

        var state = new WaitingGroupState(NullLoggerFactory.Instance) { ResumePlaying = true };
        harness.Commands.Clear();

        state.HandleRequest(
            new ReadyGroupRequest(DateTime.UtcNow, 0, false, harness.PlaylistItemId),
            group,
            GroupStateType.Waiting,
            harness.First,
            CancellationToken.None);

        Assert.Contains(harness.Commands, c => c.Command == SendCommandType.Seek);
    }

    [Fact]
    public void Ready_ClientResumedWithLowPing_AppliesTheDefaultPingFloorInMilliseconds()
    {
        var harness = new GroupHarness();
        var group = harness.Group;

        // Both members report a ping well under the default, so the floor is what decides the delay.
        group.UpdatePing(harness.First, 10);
        group.UpdatePing(harness.Second, 10);

        group.PositionTicks = TimeSpan.FromMinutes(5).Ticks;
        group.LastActivity = DateTime.UtcNow;
        group.SetBuffering(harness.First, true);
        group.SetBuffering(harness.Second, false);

        var state = new WaitingGroupState(NullLoggerFactory.Instance) { ResumePlaying = true };

        var before = DateTime.UtcNow;
        state.HandleRequest(
            new ReadyGroupRequest(DateTime.UtcNow, group.PositionTicks, true, harness.PlaylistItemId),
            group,
            GroupStateType.Waiting,
            harness.First,
            CancellationToken.None);

        // DefaultPing is expressed in milliseconds, so the floor must be converted before being
        // compared against a tick count. Without the conversion the floor is 500 ticks (0.05 ms)
        // and never applies.
        var scheduledDelay = group.LastActivity - before;
        Assert.True(
            scheduledDelay >= TimeSpan.FromMilliseconds(group.DefaultPing),
            $"expected a resume delay of at least {group.DefaultPing} ms, got {scheduledDelay.TotalMilliseconds} ms");
    }

    [Theory]
    [InlineData(4_000_000_000L)]
    [InlineData(1_000_000_000_000_000L)]
    [InlineData(long.MaxValue)]
    [InlineData(-1L)]
    public void UpdatePing_ClientReportsAnUnusablePing_IsClampedAndCannotStallTheGroup(long reportedPing)
    {
        var harness = new GroupHarness();
        var group = harness.Group;

        group.UpdatePing(harness.First, reportedPing);

        Assert.InRange(group.GetHighestPing(), 0, group.MaxPing);

        // The reported ping is scaled into the group's resume point, so an unclamped value either
        // pushes playback months out or overflows the arithmetic outright.
        var state = new PlayingGroupState(NullLoggerFactory.Instance);
        var before = DateTime.UtcNow;
        state.HandleRequest(
            new UnpauseGroupRequest(),
            group,
            GroupStateType.Paused,
            harness.First,
            CancellationToken.None);

        Assert.InRange(group.LastActivity - before, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task SessionJoined_JoinerNeverReportsReady_GroupResumesWithoutIt()
    {
        var harness = new GroupHarness(groupWaitTimeout: 200);
        var group = harness.Group;

        group.PositionTicks = TimeSpan.FromMinutes(5).Ticks;
        group.LastActivity = DateTime.UtcNow;
        group.SetState(new PlayingGroupState(NullLoggerFactory.Instance));

        // A session joins while the group is playing: the group pauses and waits for it.
        var joiner = harness.NewSession("joiner");
        group.SessionJoin(joiner, new JoinGroupRequest(group.GroupId), CancellationToken.None);

        Assert.Equal(GroupStateType.Waiting, group.GetInfo().State);

        // The joiner's player aborts and never reports ready. Without a bounded wait the whole
        // group stays paused forever.
        await harness.WaitForState(GroupStateType.Playing);

        // Late buffer reports from the session that missed the deadline must not drag the group
        // back into waiting.
        group.HandleRequest(
            joiner,
            new BufferGroupRequest(DateTime.UtcNow, 0, false, harness.PlaylistItemId),
            CancellationToken.None);

        Assert.Equal(GroupStateType.Playing, group.GetInfo().State);
    }

    [Fact]
    public async Task SessionJoined_GroupWasPaused_TimeoutLeavesTheGroupPaused()
    {
        var harness = new GroupHarness(groupWaitTimeout: 200);
        var group = harness.Group;

        group.PositionTicks = TimeSpan.FromMinutes(5).Ticks;

        // The group has been sitting paused for a while before anyone joins.
        group.LastActivity = DateTime.UtcNow.AddMinutes(-2);
        group.SetState(new PausedGroupState(NullLoggerFactory.Instance));

        var joiner = harness.NewSession("joiner");
        group.SessionJoin(joiner, new JoinGroupRequest(group.GroupId), CancellationToken.None);

        Assert.Equal(GroupStateType.Waiting, group.GetInfo().State);

        // A group that was paused must not start playing because a member failed to report ready.
        await harness.WaitForState(GroupStateType.Paused);

        // Giving up on the joiner must not move the playback position of an already paused group.
        Assert.Equal(TimeSpan.FromMinutes(5).Ticks, group.PositionTicks);

        // Every member has to be told the group is no longer waiting.
        var recipients = harness.StateUpdates
            .Where(update => update.Update.State == GroupStateType.Paused)
            .Select(update => update.SessionId)
            .ToList();
        Assert.Contains(harness.First.Id, recipients);
        Assert.Contains(harness.Second.Id, recipients);
        Assert.Contains(joiner.Id, recipients);
    }

    [Fact]
    public async Task Ready_ReportedBeforeTheDeadline_GroupDoesNotGiveUpOnAnyone()
    {
        var harness = new GroupHarness(groupWaitTimeout: 200);
        var group = harness.Group;

        group.PositionTicks = TimeSpan.FromMinutes(5).Ticks;
        group.LastActivity = DateTime.UtcNow;
        group.SetState(new PlayingGroupState(NullLoggerFactory.Instance));

        var joiner = harness.NewSession("joiner");
        group.SessionJoin(joiner, new JoinGroupRequest(group.GroupId), CancellationToken.None);
        Assert.Equal(GroupStateType.Waiting, group.GetInfo().State);

        group.HandleRequest(
            joiner,
            new ReadyGroupRequest(DateTime.UtcNow, group.PositionTicks, true, harness.PlaylistItemId),
            CancellationToken.None);

        // Everyone reported ready, so no deadline is left to trip and force a spurious unpause.
        Assert.Equal(GroupStateType.Playing, group.GetInfo().State);
        Assert.Null(group.GroupWaitDeadline);

        var until = DateTime.UtcNow.AddMilliseconds(3 * 200);
        while (DateTime.UtcNow < until)
        {
            harness.PumpGroupWaitTimeout();
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Equal(GroupStateType.Playing, group.GetInfo().State);
    }

    [Fact]
    public async Task SetPlaylistItem_AfterATimeout_GroupWaitsForEveryoneAgain()
    {
        var harness = new GroupHarness(groupWaitTimeout: 200);
        var group = harness.Group;

        group.LastActivity = DateTime.UtcNow;
        group.SetState(new PlayingGroupState(NullLoggerFactory.Instance));

        var joiner = harness.NewSession("joiner");
        group.SessionJoin(joiner, new JoinGroupRequest(group.GroupId), CancellationToken.None);
        await harness.WaitForState(GroupStateType.Playing);

        // Giving up on a session lasts only until the group changes what it is playing.
        group.HandleRequest(
            harness.First,
            new SetPlaylistItemGroupRequest(harness.PlaylistItemId),
            CancellationToken.None);

        Assert.Equal(GroupStateType.Waiting, group.GetInfo().State);
        Assert.NotNull(group.GroupWaitDeadline);
    }

    [Fact]
    public async Task LoadProgress_SlowMemberKeepsReporting_GroupKeepsWaitingForIt()
    {
        var harness = new GroupHarness(groupWaitTimeout: 200);
        var group = harness.Group;

        group.HandleRequest(harness.First, new PlayGroupRequest(new[] { Guid.NewGuid() }, 0, 0), CancellationToken.None);
        var playlistItemId = group.PlayQueue.GetPlayingItemPlaylistId();
        group.HandleRequest(harness.First, new ReadyGroupRequest(DateTime.UtcNow, 0, false, playlistItemId), CancellationToken.None);
        Assert.Equal(GroupStateType.Waiting, group.GetInfo().State);

        // The second member takes far longer than the stall timeout, but keeps buffering more.
        var until = DateTime.UtcNow.AddMilliseconds(5 * 200);
        var buffered = 0.0;
        while (DateTime.UtcNow < until)
        {
            buffered += 0.5;
            group.HandleRequest(
                harness.Second,
                new LoadProgressGroupRequest(playlistItemId, Math.Min(1, buffered / 100), GroupMemberLoadStage.Loading) { BufferedSeconds = buffered },
                CancellationToken.None);
            harness.PumpGroupWaitTimeout();
            await Task.Delay(40, TestContext.Current.CancellationToken);
        }

        Assert.Equal(GroupStateType.Waiting, group.GetInfo().State);

        var status = group.GetWaitStatus();
        var second = status.Members.Single(m => m.UserName == "second");
        Assert.False(second.IsReady);
        Assert.Equal(GroupMemberLoadStage.Loading, second.Stage);
        Assert.NotNull(second.Progress);
        Assert.NotNull(second.BufferedSeconds);
        Assert.NotNull(second.SecondsUntilGiveUp);
        Assert.False(second.IsAbandoned);
        Assert.True(status.Members.Single(m => m.UserName == "first").IsReady);
        Assert.NotNull(status.WaitingSince);

        group.HandleRequest(harness.Second, new ReadyGroupRequest(DateTime.UtcNow, 0, false, playlistItemId), CancellationToken.None);
        Assert.Equal(GroupStateType.Playing, group.GetInfo().State);
    }

    [Fact]
    public async Task LoadProgress_MemberGoesSilent_GroupGivesUpOnIt()
    {
        var harness = new GroupHarness(groupWaitTimeout: 200);
        var group = harness.Group;

        group.HandleRequest(harness.First, new PlayGroupRequest(new[] { Guid.NewGuid() }, 0, 0), CancellationToken.None);
        var playlistItemId = group.PlayQueue.GetPlayingItemPlaylistId();
        group.HandleRequest(harness.First, new ReadyGroupRequest(DateTime.UtcNow, 0, false, playlistItemId), CancellationToken.None);
        group.HandleRequest(
            harness.Second,
            new LoadProgressGroupRequest(playlistItemId, 0.1, GroupMemberLoadStage.Loading),
            CancellationToken.None);

        await harness.WaitForState(GroupStateType.Playing);
    }

    [Fact]
    public async Task LoadProgress_MemberReportsButMakesNoProgress_GroupGivesUpOnIt()
    {
        var harness = new GroupHarness(groupWaitTimeout: 200);
        var group = harness.Group;

        group.HandleRequest(harness.First, new PlayGroupRequest(new[] { Guid.NewGuid() }, 0, 0), CancellationToken.None);
        var playlistItemId = group.PlayQueue.GetPlayingItemPlaylistId();
        group.HandleRequest(harness.First, new ReadyGroupRequest(DateTime.UtcNow, 0, false, playlistItemId), CancellationToken.None);

        // A member stuck in the same place keeps reporting, which alone must not hold the group.
        var until = DateTime.UtcNow.AddSeconds(5);
        while (group.GetInfo().State == GroupStateType.Waiting && DateTime.UtcNow < until)
        {
            group.HandleRequest(
                harness.Second,
                new LoadProgressGroupRequest(playlistItemId, 0.3, GroupMemberLoadStage.Seeking) { BufferedSeconds = 3 },
                CancellationToken.None);
            harness.PumpGroupWaitTimeout();
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.NotEqual(GroupStateType.Waiting, group.GetInfo().State);
    }

    [Fact]
    public async Task LoadProgress_OneMemberStuck_GroupKeepsWaitingForTheOneThatProgresses()
    {
        var harness = new GroupHarness(groupWaitTimeout: 200);
        var group = harness.Group;
        var third = harness.NewSession("third");
        group.SessionJoin(third, new JoinGroupRequest(group.GroupId), CancellationToken.None);

        group.HandleRequest(harness.First, new PlayGroupRequest(new[] { Guid.NewGuid() }, 0, 0), CancellationToken.None);
        var playlistItemId = group.PlayQueue.GetPlayingItemPlaylistId();
        group.HandleRequest(harness.First, new ReadyGroupRequest(DateTime.UtcNow, 0, false, playlistItemId), CancellationToken.None);

        var until = DateTime.UtcNow.AddMilliseconds(4 * 200);
        var buffered = 0.0;
        while (DateTime.UtcNow < until)
        {
            buffered += 0.5;
            group.HandleRequest(
                harness.Second,
                new LoadProgressGroupRequest(playlistItemId, null, GroupMemberLoadStage.Loading) { BufferedSeconds = buffered },
                CancellationToken.None);
            group.HandleRequest(
                third,
                new LoadProgressGroupRequest(playlistItemId, null, GroupMemberLoadStage.Loading),
                CancellationToken.None);
            harness.PumpGroupWaitTimeout();
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Equal(GroupStateType.Waiting, group.GetInfo().State);
        var status = group.GetWaitStatus();
        Assert.True(status.Members.Single(m => m.UserName == "third").IsAbandoned);
        Assert.False(status.Members.Single(m => m.UserName == "second").IsAbandoned);

        // Once the member that progressed is ready, the group plays without the stuck one.
        group.HandleRequest(harness.Second, new ReadyGroupRequest(DateTime.UtcNow, 0, false, playlistItemId), CancellationToken.None);
        Assert.Equal(GroupStateType.Playing, group.GetInfo().State);
    }

    [Fact]
    public void LoadProgress_ForAnotherItem_IsIgnored()
    {
        var harness = new GroupHarness();
        var group = harness.Group;

        group.HandleRequest(harness.First, new PlayGroupRequest(new[] { Guid.NewGuid() }, 0, 0), CancellationToken.None);

        group.HandleRequest(
            harness.Second,
            new LoadProgressGroupRequest(Guid.NewGuid(), 0.9, GroupMemberLoadStage.Buffering),
            CancellationToken.None);

        var second = group.GetWaitStatus().Members.Single(m => m.UserName == "second");
        Assert.Equal(GroupMemberLoadStage.Loading, second.Stage);
        Assert.Null(second.Progress);
    }

    [Fact]
    public void LoadProgress_OutOfRange_IsClamped()
    {
        var harness = new GroupHarness();
        var group = harness.Group;

        group.HandleRequest(harness.First, new PlayGroupRequest(new[] { Guid.NewGuid() }, 0, 0), CancellationToken.None);
        var playlistItemId = group.PlayQueue.GetPlayingItemPlaylistId();

        group.HandleRequest(
            harness.Second,
            new LoadProgressGroupRequest(playlistItemId, 7, GroupMemberLoadStage.Buffering),
            CancellationToken.None);
        Assert.Equal(1, group.GetWaitStatus().Members.Single(m => m.UserName == "second").Progress);

        group.HandleRequest(
            harness.Second,
            new LoadProgressGroupRequest(playlistItemId, double.NaN, GroupMemberLoadStage.Buffering),
            CancellationToken.None);
        Assert.Null(group.GetWaitStatus().Members.Single(m => m.UserName == "second").Progress);
    }

    [Fact]
    public async Task LoadProgress_KeepsReportingPastTheMaximumWait_GroupGivesUp()
    {
        var harness = new GroupHarness(groupWaitTimeout: 10_000, maxGroupWait: 300);
        var group = harness.Group;

        group.HandleRequest(harness.First, new PlayGroupRequest(new[] { Guid.NewGuid() }, 0, 0), CancellationToken.None);
        var playlistItemId = group.PlayQueue.GetPlayingItemPlaylistId();
        group.HandleRequest(harness.First, new ReadyGroupRequest(DateTime.UtcNow, 0, false, playlistItemId), CancellationToken.None);

        var until = DateTime.UtcNow.AddSeconds(5);
        while (group.GetInfo().State == GroupStateType.Waiting && DateTime.UtcNow < until)
        {
            group.HandleRequest(
                harness.Second,
                new LoadProgressGroupRequest(playlistItemId, null, GroupMemberLoadStage.Loading),
                CancellationToken.None);
            harness.PumpGroupWaitTimeout();
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Equal(GroupStateType.Playing, group.GetInfo().State);
    }

    [Fact]
    public void Members_AreShownByDisplayName()
    {
        var displayNames = new Mock<IUserDisplayNameProvider>();
        displayNames.Setup(d => d.GetDisplayName(It.IsAny<Guid>())).Returns("Andy");
        var harness = new GroupHarness(displayNames: displayNames.Object);

        Assert.All(harness.Group.GetWaitStatus().Members, m => Assert.Equal("Andy", m.UserName));
        Assert.Equal(new[] { "Andy" }, harness.Group.GetInfo().Participants);
    }

    private sealed class GroupHarness
    {
        private readonly ISessionManager _sessionManager;
        private readonly Guid _userId;

        public GroupHarness(long? groupWaitTimeout = null, long? maxGroupWait = null, IUserDisplayNameProvider? displayNames = null)
        {
            var userManager = new Mock<IUserManager>();
            var sessionManager = new Mock<ISessionManager>();
            var libraryManager = new Mock<ILibraryManager>();

            var user = new User("tester", "auth-provider", "pwdreset-provider");
            userManager.Setup(m => m.GetUserById(It.IsAny<Guid>())).Returns(user);

            var item = new Mock<BaseItem>();
            item.Setup(i => i.IsVisibleStandalone(It.IsAny<User>())).Returns(true);
            item.Object.RunTimeTicks = TimeSpan.FromHours(2).Ticks;
            libraryManager.Setup(m => m.GetItemById(It.IsAny<Guid>())).Returns(item.Object);

            sessionManager
                .Setup(m => m.SendSyncPlayCommand(It.IsAny<string>(), It.IsAny<SendCommand>(), It.IsAny<CancellationToken>()))
                .Callback<string, SendCommand, CancellationToken>((_, command, _) => Commands.Add(command))
                .Returns(Task.CompletedTask);

            sessionManager
                .Setup(m => m.SendSyncPlayGroupUpdate(It.IsAny<string>(), It.IsAny<GroupUpdate<GroupStateUpdate>>(), It.IsAny<CancellationToken>()))
                .Callback((string sessionId, GroupUpdate<GroupStateUpdate> update, CancellationToken _) => StateUpdates.Add((sessionId, update.Data)))
                .Returns(Task.CompletedTask);

            Group = new SyncPlayGroup(
                NullLoggerFactory.Instance,
                userManager.Object,
                sessionManager.Object,
                libraryManager.Object)
            {
                GroupWaitTimeout = groupWaitTimeout ?? SyncPlayGroup.DefaultGroupWaitTimeout,
                MaxGroupWait = maxGroupWait ?? SyncPlayGroup.DefaultMaxGroupWait,
                DisplayNames = displayNames!
            };

            _sessionManager = sessionManager.Object;
            _userId = user.Id;

            First = NewSession("first");
            Second = NewSession("second");

            Group.CreateGroup(First, new NewGroupRequest("group"), CancellationToken.None);
            Group.SessionJoin(Second, new JoinGroupRequest(Group.GroupId), CancellationToken.None);
            Group.SetPlayQueue(new List<Guid> { Guid.NewGuid() }, 0, 0);
            PlaylistItemId = Group.PlayQueue.GetPlayingItemPlaylistId();
        }

        public SyncPlayGroup Group { get; }

        public List<(string SessionId, GroupStateUpdate Update)> StateUpdates { get; } = new();

        public SessionInfo First { get; }

        public SessionInfo Second { get; }

        public Guid PlaylistItemId { get; }

        public List<SendCommand> Commands { get; } = new List<SendCommand>();

        // Mirrors the sweep SyncPlayManager runs on a timer.
        public void PumpGroupWaitTimeout()
        {
            var group = Group;

            // Group lock required as Group is not thread-safe.
            lock (group)
            {
                group.HandleGroupWaitTimeout(CancellationToken.None);
            }
        }

        public async Task WaitForState(GroupStateType expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Group.GetInfo().State != expected && DateTime.UtcNow < deadline)
            {
                PumpGroupWaitTimeout();
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.Equal(expected, Group.GetInfo().State);
        }

        public SessionInfo NewSession(string id)
        {
            return new SessionInfo(_sessionManager, NullLogger.Instance)
            {
                Id = id,
                UserId = _userId,
                UserName = id
            };
        }
    }
}
