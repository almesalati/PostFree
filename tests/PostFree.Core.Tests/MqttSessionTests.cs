using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MQTTnet.Protocol;
using MQTTnet.Server;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

/// <summary><see cref="MqttSession"/> against an in-process broker that wants alice / secret.</summary>
public sealed class MqttSessionTests : IAsyncLifetime
{
    MqttServer _broker = null!;
    int _port;

    public async ValueTask InitializeAsync()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var factory = new MqttServerFactory();
        _broker = factory.CreateMqttServer(factory.CreateServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(_port).Build());
        _broker.ValidatingConnectionAsync += e =>
        {
            if (e.UserName != "alice" || e.Password != "secret") e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
            return Task.CompletedTask;
        };
        await _broker.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _broker.StopAsync();
        _broker.Dispose();
    }

    RequestItem Request(string clientId, params MqttSubscription[] subscriptions) => new()
    {
        Kind = RequestKind.Mqtt,
        Url = "mqtt://localhost:{{port}}",
        Auth = new AuthConfig { Type = AuthType.Basic, Values = { [AuthKeys.Username] = "alice", [AuthKeys.Password] = "{{pass}}" } },
        Mqtt = new MqttSettings { ClientId = clientId, Subscriptions = [.. subscriptions] },
    };

    VariableContext Vars() => new() { Environment = { ["port"] = $"{_port}", ["pass"] = "secret", ["room"] = "kitchen" } };

    /// <summary>A connected session with its messages and notices collected.</summary>
    sealed class Probe : IAsyncDisposable
    {
        public readonly MqttSession Session = new();
        public readonly BlockingCollection<MqttMessage> Messages = [];
        public readonly ConcurrentQueue<MqttNotice> Notices = new();

        public Probe()
        {
            Session.Message += Messages.Add;
            Session.Notice += Notices.Enqueue;
        }

        public MqttMessage Next(MqttDirection direction = MqttDirection.Received)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var m = Messages.Take(timeout.Token);
                if (m.Direction == direction) return m;
            }
        }

        public async Task Until(Func<MqttNotice, bool> match)
        {
            for (var i = 0; i < 500 && !Notices.Any(match); i++) await Task.Delay(20);
            Assert.True(Notices.Any(match), string.Join(" | ", Notices.Select(n => n.Text)));
        }

        public ValueTask DisposeAsync() => Session.DisposeAsync();
    }

    [Fact]
    public async Task Connects_subscribes_and_receives_retained_qos1_and_mqtt5_properties()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var publisher = new Probe())
        {
            await publisher.Session.ConnectAsync(Request("pub"), Vars(), ct);
            await publisher.Session.PublishAsync(new MqttMessageSettings { Topic = "{{room}}/door", Payload = "open", Qos = 1, Retain = true }, Vars(), ct);
            var first = publisher.Next(MqttDirection.Sent);
            Assert.Equal(("kitchen/door", "open", 1, true), (first.Topic, Encoding.UTF8.GetString(first.Payload), first.Qos, first.Retain));
        }

        await using var sub = new Probe();
        await sub.Session.ConnectAsync(Request("sub", new MqttSubscription { Topic = "{{room}}/#", Qos = 1 }, new MqttSubscription { Topic = "off/#", Enabled = false }), Vars(), ct);
        Assert.True(sub.Session.IsConnected);
        Assert.Contains(sub.Notices, n => n.Text == "Subscribed to kitchen/# (QoS 1)");

        var retained = sub.Next();
        Assert.Equal(("kitchen/door", "open", true), (retained.Topic, Encoding.UTF8.GetString(retained.Payload), retained.Retain));

        await sub.Session.PublishAsync(new MqttMessageSettings
        {
            Topic = "kitchen/temp", Payload = """{"c":21}""", Qos = 1, ContentType = "application/json",
            UserProperties = [new() { Key = "unit", Value = "{{room}}" }, new() { Key = "off", Value = "x", Enabled = false }],
        }, Vars(), ct);
        var sent = sub.Next(MqttDirection.Sent);
        Assert.Equal(("kitchen/temp", 1, "application/json"), (sent.Topic, sent.Qos, sent.ContentType));

        var echo = sub.Next(); // our own subscription delivers it back
        Assert.Equal(("kitchen/temp", """{"c":21}""", 1, false), (echo.Topic, Encoding.UTF8.GetString(echo.Payload), echo.Qos, echo.Retain));
        Assert.Equal("application/json", echo.ContentType);
        Assert.Equal([new("unit", "kitchen")], echo.UserProperties);
    }

    [Fact]
    public async Task Subscriptions_change_while_connected_and_mqtt_311_works()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var probe = new Probe();
        var request = Request("v311", new MqttSubscription { Topic = "a/#" });
        request.Mqtt!.Version = MqttVersion.V311;
        await probe.Session.ConnectAsync(request, Vars(), ct);

        await probe.Session.ApplySubscriptionsAsync([new MqttSubscription { Topic = "b/#", Qos = 2 }], Vars(), ct);
        Assert.Contains(probe.Notices, n => n.Text == "Unsubscribed from a/#");
        Assert.Contains(probe.Notices, n => n.Text == "Subscribed to b/# (QoS 2)");

        // 3.1.1 has no properties: they are left out rather than failing the publish.
        await probe.Session.PublishAsync(new MqttMessageSettings { Topic = "a/1", Payload = "gone" }, Vars(), ct);
        await probe.Session.PublishAsync(new MqttMessageSettings { Topic = "b/1", Payload = "here", Qos = 2, ContentType = "text/plain" }, Vars(), ct);
        var m = probe.Next();
        Assert.Equal(("b/1", "here", 2, null), (m.Topic, Encoding.UTF8.GetString(m.Payload), m.Qos, m.ContentType));
    }

    [Fact]
    public async Task Wrong_credentials_are_a_readable_refusal()
    {
        await using var session = new MqttSession();
        var vars = Vars();
        vars.Environment["pass"] = "wrong";
        var ex = await Assert.ThrowsAsync<MqttSessionException>(() => session.ConnectAsync(Request("bad"), vars, TestContext.Current.CancellationToken));
        Assert.True(ex.IsRefusal);
        Assert.Equal("Connection refused: bad username or password.", ex.Message);
        Assert.False(session.IsConnected);
    }

    [Fact]
    public async Task A_dropped_connection_reconnects_and_subscribes_again_or_ends_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var probe = new Probe();
        probe.Session.AutoReconnect = true;
        probe.Session.ReconnectDelay = TimeSpan.FromMilliseconds(50);
        await probe.Session.ConnectAsync(Request("flaky", new MqttSubscription { Topic = "t/#", Qos = 1 }), Vars(), ct);

        await _broker.DisconnectClientAsync("flaky", new MqttServerClientDisconnectOptions { ReasonCode = MqttDisconnectReasonCode.AdministrativeAction });
        await probe.Until(n => n.Status == MqttStatus.Reconnecting);
        await probe.Until(n => n.Text == "Reconnected");
        Assert.True(probe.Session.IsConnected);

        await probe.Session.PublishAsync(new MqttMessageSettings { Topic = "t/1", Payload = "back", Qos = 1 }, Vars(), ct);
        Assert.Equal("back", Encoding.UTF8.GetString(probe.Next().Payload)); // subscribed again (clean start dropped the old session)

        probe.Session.AutoReconnect = false;
        await _broker.DisconnectClientAsync("flaky", new MqttServerClientDisconnectOptions { ReasonCode = MqttDisconnectReasonCode.AdministrativeAction });
        await probe.Until(n => n.Status == MqttStatus.Closed);
        Assert.False(probe.Session.IsConnected);
    }

    [Fact]
    public async Task Unsupported_scheme_and_unreachable_broker_fail_clearly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var a = new MqttSession();
        var request = Request("x");
        request.Url = "http://localhost:1";
        Assert.Contains("mqtt://, mqtts://, ws:// or wss://", (await Assert.ThrowsAsync<ArgumentException>(() => a.ConnectAsync(request, Vars(), ct))).Message);

        await using var b = new MqttSession();
        request.Url = "mqtt://127.0.0.1:1";
        await Assert.ThrowsAsync<MqttSessionException>(() => b.ConnectAsync(request, Vars(), ct));
    }
}
