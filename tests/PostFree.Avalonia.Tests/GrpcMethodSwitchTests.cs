using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Switching the gRPC method swaps the message: each method keeps its own, instead of keeping one written for another type.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class GrpcMethodSwitchTests
{
    [Fact]
    public Task Switching_methods_with_a_filled_message_swaps_in_each_methods_own_message() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        Directory.CreateDirectory(Path.Combine(root, "protos"));
        File.WriteAllText(Path.Combine(root, "protos", "shop.proto"), """
            syntax = "proto3";
            package tpl;
            message OrderRequest { string sku = 1; int32 count = 2; }
            message RefundRequest { string order_id = 1; string reason = 2; }
            message Ack { bool ok = 1; }
            service Shop {
              rpc Order (OrderRequest) returns (Ack);
              rpc Reorder (OrderRequest) returns (Ack);
              rpc Refund (RefundRequest) returns (Ack);
            }
            """);
        var store = new WorkspaceStore(root);
        var shop = store.CreateCollection(store.Load(), "Shop");
        var call = store.CreateRequest(shop, "Call", RequestKind.Grpc);
        call.Url = "localhost:50051";
        call.Grpc = new() { Service = "tpl.Shop", Method = "Order", UseReflection = false, Plaintext = true, ProtoFiles = ["protos/shop.proto"] };
        store.Save(call);
        var (window, _, ws) = await Open(root);
        try
        {
            ws.Open(ws.Workspace.Collections.Single(c => c.Name == "Shop").Requests.Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            await tab.LoadFromProtosCommand.ExecuteAsync(null);
            Assert.Null(tab.GrpcSchemaError);
            Assert.Equal("Unary", tab.GrpcMethodKind);
            const string order = """{ "sku": "A-1", "count": 2 }""";
            tab.GrpcMessage = order;

            tab.PickGrpcMethodCommand.Execute(new GrpcPickerRow("tpl.Shop", "Refund", "Unary"));
            Assert.Contains("orderId", tab.GrpcMessage); // Refund's own template, not Order's JSON
            Assert.DoesNotContain("sku", tab.GrpcMessage);
            await Task.Delay(400); // validation runs 300 ms after a change
            await Settle();
            Assert.Empty(tab.GrpcErrors);

            tab.PickGrpcMethodCommand.Execute(new GrpcPickerRow("tpl.Shop", "Order", "Unary"));
            Assert.Equal(order, tab.GrpcMessage); // back: the message written for it

            tab.PickGrpcMethodCommand.Execute(new GrpcPickerRow("tpl.Shop", "Reorder", "Unary"));
            Assert.Equal(order, tab.GrpcMessage); // same input type: the message fits and stays
        }
        finally { Close(window, root); }
    });
}
