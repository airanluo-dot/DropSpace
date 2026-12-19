using DropSpace.Core.Island;
using DropSpace.Core.Overlay;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DropSpace.Core.Tests;

[TestClass]
public sealed class IslandSearchMotionTests
{
    [TestMethod]
    [DataRow(60)]
    [DataRow(120)]
    [DataRow(144)]
    [DataRow(240)]
    public void SearchCanReverseDuringAPageChangeAndSettleWithoutLosingThePage(int hz)
    {
        var step = TimeSpan.FromSeconds(1d / hz);
        var transition = new IslandPageTransition();
        transition.Select(IslandPage.Music, false);
        transition.Step(step);
        transition.SelectSearch(true, false);
        transition.Step(step);
        Assert.IsTrue(transition.SearchProgress is > 0 and < 1);
        var midway = transition.SearchProgress;
        transition.SelectSearch(false, false);
        Assert.AreEqual(midway, transition.SearchProgress);
        transition.Step(step);
        transition.SelectSearch(true, false);
        for (var i = 0; i < hz / 2; i++)
        {
            transition.Step(step);
            Assert.IsTrue(transition.SearchProgress is >= 0 and <= 1);
            Assert.AreEqual(1, Enum.GetValues<IslandPage>().Sum(transition.Progress), .00001);
        }
        Assert.IsFalse(transition.IsAnimating);
        Assert.AreEqual(1, transition.SearchProgress);
        Assert.AreEqual(1, transition.Progress(IslandPage.Music));
        transition.SelectSearch(false, false);
        for (var i = 0; i < hz / 2; i++) transition.Step(step);
        Assert.AreEqual(0, transition.SearchProgress);
        Assert.AreEqual((double)IslandPage.Music, transition.Position);
        Assert.IsFalse(transition.IsAnimating);
    }

    [TestMethod]
    public void ImmediateSearchRetiresOutstandingMotion()
    {
        var transition = new IslandPageTransition();
        transition.SelectSearch(true, false);
        transition.Step(TimeSpan.FromMilliseconds(40));
        transition.SelectSearch(false, true);
        Assert.IsFalse(transition.IsAnimating);
        Assert.AreEqual(0, transition.SearchProgress);
        transition.SelectSearch(true, true);
        transition.Step(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, transition.SearchProgress);
        Assert.IsFalse(transition.IsAnimating);
    }

    private sealed class IslandTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public void IdenticalPlaybackRefreshesHonorVolumeNotificationAndHideDeadlines()
    {
        var time = new IslandTime();
        var island = new IslandExperienceCoordinator(time);
        void Playing() => island.UpdateMedia(true, true, true, 3000, "track");
        Playing();
        island.Notify();
        var notification = island.Current.NextDeadline;
        island.VolumeChanged();
        var both = island.Current;
        Assert.IsTrue(both.NextDeadline < notification);
        Playing();
        Assert.AreSame(both, island.Current);

        time.Now = both.NextDeadline!.Value;
        Playing();
        Assert.AreEqual(notification, island.Current.NextDeadline);
        Assert.AreEqual(IslandContentKind.Notification, island.Current.CompactContent);
        time.Now = notification!.Value;
        Playing();
        Assert.AreEqual(IslandContentKind.Music, island.Current.CompactContent);
        island.UpdateMedia(true, false, true, 3000, "track");
        var hiding = island.Current;
        Assert.IsTrue(hiding.PendingHide);
        time.Now = hiding.NextDeadline!.Value;
        island.UpdateMedia(true, false, true, 3000, "track");
        Assert.AreEqual(OverlayState.Dismissing, island.Current.State);
        Playing();
        Assert.AreEqual(OverlayState.Compact, island.Current.State);
        Assert.IsNull(island.Current.NextDeadline);
    }
}
