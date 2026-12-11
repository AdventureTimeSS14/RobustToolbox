using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Server.GameObjects;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsLodTest : RobustIntegrationTest
{
    private sealed record Setup(
        ServerIntegrationInstance Server,
        ClientIntegrationInstance Client,
        IEntityManager SEntMan,
        IEntityManager CEntMan,
        NetEntity Near,
        NetEntity Far,
        NetEntity Player,
        EntityUid Map);

    private async Task<(IAsyncDisposable pair, Setup setup)> Start(bool lod)
    {
        var pair = await StartConnectedPair();
        var (client, server) = pair;

        var sEntMan = server.ResolveDependency<IEntityManager>();
        var cEntMan = client.ResolveDependency<IEntityManager>();
        var confMan = server.ResolveDependency<IConfigurationManager>();
        var sPlayerMan = server.ResolveDependency<ISharedPlayerManager>();

        await server.WaitPost(() =>
        {
            confMan.SetCVar(CVars.NetPVS, true);
            confMan.SetCVar(PvsLodCVars.LodEnabled, lod);
            confMan.SetCVar(PvsLodCVars.LodInterval, 3);
            confMan.SetCVar(PvsLodCVars.LodHalfWidth, 2f);
            confMan.SetCVar(PvsLodCVars.LodHalfHeight, 2f);
            confMan.SetCVar(PvsLodCVars.LodMargin, 0f);
        });

        await RunTicksSync(server, client, 10);

        NetEntity near = default;
        NetEntity far = default;
        NetEntity playerNet = default;
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            map = server.System<SharedMapSystem>().CreateMap();
            var player = sEntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            playerNet = sEntMan.GetNetEntity(player);
            near = sEntMan.GetNetEntity(sEntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(0.5f, 0.5f))));
            far = sEntMan.GetNetEntity(sEntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(10.5f, 0.5f))));

            var session = sPlayerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            sPlayerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 10);
        return (pair, new Setup(server, client, sEntMan, cEntMan, near, far, playerNet, map));
    }

    private static async Task Rename(Setup s, NetEntity target, string name)
    {
        await s.Server.WaitPost(() =>
            s.Server.System<MetaDataSystem>().SetEntityName(s.SEntMan.GetEntity(target), name));
    }

    private static string? ClientName(Setup s, NetEntity target)
    {
        return s.CEntMan.TryGetEntity(target, out var uid) ? s.CEntMan.GetComponent<MetaDataComponent>(uid.Value).EntityName : null;
    }

    private const int MaxLatency = 30;

    private async Task<int[]> MeasureLatencies(Setup s, NetEntity target, int changes)
    {
        var latencies = new int[changes];
        for (var i = 0; i < changes; i++)
        {
            var name = $"{target}-{i}";
            await Rename(s, target, name);

            var ticks = 0;
            while (ClientName(s, target) != name && ticks < MaxLatency)
            {
                await RunTicksSync(s.Server, s.Client, 1);
                ticks++;
            }

            latencies[i] = ticks;
        }

        return latencies;
    }

    [Test]
    public async Task FarEntityIsThrottledButConverges()
    {
        var (pair, s) = await Start(lod: true);
        await using var _ = pair;

        Assert.That(ClientName(s, s.Far), Is.Not.Null);
        Assert.That(ClientName(s, s.Near), Is.Not.Null);

        var near = await MeasureLatencies(s, s.Near, 12);
        var far = await MeasureLatencies(s, s.Far, 12);

        Assert.That(near.Max(), Is.LessThan(MaxLatency));
        Assert.That(far.Max(), Is.LessThan(MaxLatency));
        Assert.That(far.Max(), Is.GreaterThan(near.Max()));
        Assert.That(far.Max() - near.Max(), Is.LessThanOrEqualTo(2));

        await Rename(s, s.Far, "final");
        await RunTicksSync(s.Server, s.Client, 6);
        Assert.That(ClientName(s, s.Far), Is.EqualTo("final"));
    }

    [Test]
    public async Task FarEntityIsNotThrottledWhenDisabled()
    {
        var (pair, s) = await Start(lod: false);
        await using var _ = pair;

        var near = await MeasureLatencies(s, s.Near, 12);
        var far = await MeasureLatencies(s, s.Far, 12);
        Assert.That(far.Max(), Is.EqualTo(near.Max()));
    }

    [Test]
    public async Task SingleChangeThenSilenceIsNotLost()
    {
        var (pair, s) = await Start(lod: true);
        await using var _ = pair;

        for (var i = 0; i < 6; i++)
        {
            var name = $"once-{i}";
            await Rename(s, s.Far, name);
            await RunTicksSync(s.Server, s.Client, 1 + i % 3);
            await RunTicksSync(s.Server, s.Client, 6);
            Assert.That(ClientName(s, s.Far), Is.EqualTo(name));
        }
    }

    private async Task AssertNotThrottled(Setup s, NetEntity target)
    {
        var near = await MeasureLatencies(s, s.Near, 12);
        var other = await MeasureLatencies(s, target, 12);
        Assert.That(other.Max(), Is.EqualTo(near.Max()));
    }

    [Test]
    public async Task GridIsNeverThrottled()
    {
        var (pair, s) = await Start(lod: true);
        await using var _ = pair;

        NetEntity grid = default;
        await s.Server.WaitPost(() =>
        {
            var gridUid = s.Server.System<SharedMapSystem>().CreateGridEntity(s.Map).Owner;
            s.Server.System<SharedTransformSystem>().SetLocalPosition(gridUid, new Vector2(10.5f, 0.5f));
            grid = s.SEntMan.GetNetEntity(gridUid);
        });
        await RunTicksSync(s.Server, s.Client, 10);

        Assert.That(ClientName(s, grid), Is.Not.Null);
        await AssertNotThrottled(s, grid);
    }

    [Test]
    public async Task SessionOverrideIsNeverThrottled()
    {
        var (pair, s) = await Start(lod: true);
        await using var _ = pair;

        await s.Server.WaitPost(() =>
        {
            var session = s.Server.ResolveDependency<ISharedPlayerManager>().Sessions.First();
            s.Server.System<Robust.Server.GameStates.PvsOverrideSystem>().AddSessionOverride(s.SEntMan.GetEntity(s.Far), session);
        });
        await RunTicksSync(s.Server, s.Client, 5);

        await AssertNotThrottled(s, s.Far);
    }

    [Test]
    public async Task SecondViewerDisablesLod()
    {
        var (pair, s) = await Start(lod: true);
        await using var _ = pair;

        await s.Server.WaitPost(() =>
        {
            var session = s.Server.ResolveDependency<ISharedPlayerManager>().Sessions.First();
            var camera = s.SEntMan.SpawnAttachedTo(null, new EntityCoordinates(s.Map, new Vector2(10.5f, 3f)));
            s.Server.System<ViewSubscriberSystem>().AddViewSubscriber(camera, session);
        });
        await RunTicksSync(s.Server, s.Client, 5);

        await AssertNotThrottled(s, s.Far);
    }

    [Test]
    public async Task ViewerScaleOverrideCoversZoomedOutScreen()
    {
        var (pair, s) = await Start(lod: true);
        await using var _ = pair;

        await s.Server.WaitPost(() =>
            s.Server.System<Robust.Server.GameStates.PvsOverrideSystem>().SetLodViewer(s.SEntMan.GetEntity(s.Player), 10f, true));
        await RunTicksSync(s.Server, s.Client, 5);

        await AssertNotThrottled(s, s.Far);
    }

#if DEBUG
    [Test]
    public async Task DroppedStatesDoNotLoseDeferredChanges()
    {
        var (pair, s) = await Start(lod: true);
        await using var _ = pair;

        var stateMan = (ClientGameStateManager) s.Client.ResolveDependency<IClientGameStateManager>();

        for (var round = 0; round < 6; round++)
        {
            await Rename(s, s.Far, $"lossy-{round}");
            await RunTicksSync(s.Server, s.Client, 1 + round % 3);

            stateMan.DropStates = true;
            await RunTicksSync(s.Server, s.Client, 2 + round % 2);
            stateMan.DropStates = false;

            await RunTicksSync(s.Server, s.Client, 10);
            Assert.That(ClientName(s, s.Far), Is.EqualTo($"lossy-{round}"));
        }
    }
#endif

    [Test]
    public async Task NewChildOfDeferredParentArrivesInsideContainer()
    {
        var (pair, s) = await Start(lod: true);
        await using var _ = pair;

        var sContainers = s.Server.System<SharedContainerSystem>();
        var cContainers = s.Client.System<SharedContainerSystem>();
        var children = new System.Collections.Generic.List<NetEntity>();

        for (var i = 0; i < 6; i++)
        {
            await s.Server.WaitPost(() =>
            {
                var far = s.SEntMan.GetEntity(s.Far);
                var container = sContainers.EnsureContainer<Container>(far, "lod_test");
                var child = s.SEntMan.SpawnEntity(null, MapCoordinates.Nullspace);
                Assert.That(sContainers.Insert(child, container));
                children.Add(s.SEntMan.GetNetEntity(child));
            });

            for (var t = 0; t < 4; t++)
            {
                await RunTicksSync(s.Server, s.Client, 1);
                await s.Client.WaitPost(() =>
                {
                    foreach (var net in children)
                    {
                        if (!s.CEntMan.TryGetEntity(net, out var child))
                            continue;

                        Assert.That(cContainers.IsEntityInContainer(child.Value), $"{net} пришла к клиенту вне контейнера");
                    }
                });
            }
        }

        await RunTicksSync(s.Server, s.Client, 10);
        await s.Client.WaitPost(() =>
        {
            foreach (var net in children)
            {
                Assert.That(s.CEntMan.TryGetEntity(net, out var child), Is.True, $"{net} не дошла до клиента");
                Assert.That(cContainers.IsEntityInContainer(child!.Value), Is.True);
            }
        });
    }
}
