using DeployAI.Core.AppSpec;
using Xunit;
using static DeployAI.Tests.AppSpec.AppSpecValidatorTests;

namespace DeployAI.Tests.AppSpec;

public class ReferenceGraphTests
{
    [Fact]
    public void EmptySpec_OrdersNothing()
    {
        var order = ReferenceGraph.Order(SpecOf([]));

        Assert.Empty(order.Order);
        Assert.Empty(order.BrokenCycles);
    }

    [Fact]
    public void DatastoresComeFirst_ByName()
    {
        var spec = SpecOf(
            [Service("api", ServiceKind.Private)],
            new DatastoreSpec("redis", DatastoreEngine.Redis),
            new DatastoreSpec("db", DatastoreEngine.Postgres));

        Assert.Equal(new[] { "db", "redis", "api" }, ReferenceGraph.Order(spec).Order);
    }

    [Fact]
    public void ApiBeforeWeb_WhenWebReferencesApi()
    {
        var spec = SpecOf(
            [
                Service("a-site", ServiceKind.Static, Ref("API", "${{zz-api.PUBLIC_URL}}")),
                Service("zz-api", ServiceKind.Web),
            ]);

        var order = ReferenceGraph.Order(spec);

        Assert.Equal(new[] { "zz-api", "a-site" }, order.Order);
        Assert.Empty(order.BrokenCycles);
    }

    [Fact]
    public void ReferenceBeatsKindRank()
    {
        // A private service ranks before a web one, but it needs the web service's address first.
        var spec = SpecOf(
            [
                Service("internal", ServiceKind.Private, Ref("CALLBACK", "${{public-api.PUBLIC_URL}}")),
                Service("public-api", ServiceKind.Web),
            ]);

        Assert.Equal(new[] { "public-api", "internal" }, ReferenceGraph.Order(spec).Order);
    }

    [Fact]
    public void SplitOriginCycle_IsBrokenApiFirst_AndReported()
    {
        var order = ReferenceGraph.Order(SplitOrigin());

        Assert.Equal(new[] { "db", "api", "web" }, order.Order);
        var cycle = Assert.Single(order.BrokenCycles);
        Assert.Equal(new[] { "api", "web" }, cycle);
    }

    [Fact]
    public void WorkerComesAfterWeb()
    {
        var spec = SpecOf(
            [
                Service("a-worker", ServiceKind.Worker),
                Service("z-web", ServiceKind.Web),
            ]);

        Assert.Equal(new[] { "z-web", "a-worker" }, ReferenceGraph.Order(spec).Order);
    }

    [Fact]
    public void KindRank_PrivateWebWorkerCronStatic()
    {
        var spec = SpecOf(
            [
                Service("a", ServiceKind.Static),
                Service("b", ServiceKind.Cron),
                Service("c", ServiceKind.Worker),
                Service("d", ServiceKind.Web),
                Service("e", ServiceKind.Private),
            ]);

        Assert.Equal(new[] { "e", "d", "c", "b", "a" }, ReferenceGraph.Order(spec).Order);
    }

    [Fact]
    public void EqualRanks_AreOrderedByName_RegardlessOfInputOrder()
    {
        var forward = SpecOf([Service("alpha", ServiceKind.Web), Service("beta", ServiceKind.Web), Service("gamma", ServiceKind.Web)]);
        var backward = SpecOf([Service("gamma", ServiceKind.Web), Service("beta", ServiceKind.Web), Service("alpha", ServiceKind.Web)]);

        Assert.Equal(new[] { "alpha", "beta", "gamma" }, ReferenceGraph.Order(forward).Order);
        Assert.Equal(ReferenceGraph.Order(forward), ReferenceGraph.Order(backward), new ReferenceOrderComparer());
    }

    [Fact]
    public void SelfReference_IsNotACycle()
    {
        var spec = SpecOf([Service("app", ServiceKind.Web, Ref("SELF", "${{app.PUBLIC_URL}}"))]);

        var order = ReferenceGraph.Order(spec);

        Assert.Equal(new[] { "app" }, order.Order);
        Assert.Empty(order.BrokenCycles);
    }

    [Fact]
    public void CycleWaitsForItsOwnDependencies()
    {
        // b and c reference each other; c also needs a. The cycle must not be broken before a is up.
        var spec = SpecOf(
            [
                Service("a", ServiceKind.Static),
                Service("b", ServiceKind.Private, Ref("C", "${{c.PRIVATE_URL}}")),
                Service("c", ServiceKind.Private, Ref("B", "${{b.PRIVATE_URL}}"), Ref("A", "${{a.PUBLIC_URL}}")),
            ]);

        var order = ReferenceGraph.Order(spec);

        Assert.Equal(new[] { "a", "b", "c" }, order.Order);
        Assert.Equal(new[] { "b", "c" }, Assert.Single(order.BrokenCycles));
    }

    [Fact]
    public void UnknownAndMalformedReferences_DoNotThrowOrAddNodes()
    {
        var spec = SpecOf([Service("web", ServiceKind.Static, Ref("X", "${{ghost.PUBLIC_URL}} ${{bad.}}"))]);

        Assert.Equal(new[] { "web" }, ReferenceGraph.Order(spec).Order);
    }

    private sealed class ReferenceOrderComparer : IEqualityComparer<ReferenceOrder>
    {
        public bool Equals(ReferenceOrder? x, ReferenceOrder? y) =>
            x!.Order.SequenceEqual(y!.Order)
            && x.BrokenCycles.Count == y.BrokenCycles.Count
            && x.BrokenCycles.Zip(y.BrokenCycles).All(p => p.First.SequenceEqual(p.Second));

        public int GetHashCode(ReferenceOrder obj) => 0;
    }
}
