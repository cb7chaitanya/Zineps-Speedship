using RapidPost.Carrier;
using Xunit;
using Zineps.Carriers;

namespace RapidPost.Carrier.Tests;

public class RapidPostCarrierTests
{
    private static CreateShipmentRequest Request(string clientRef) =>
        new(clientRef, "1 Test St, Testville", 1.5m);

    [Fact]
    public async Task Create_shipment_then_get_label_works_behind_ICarrierIntegration()
    {
        var client = new FakeRapidPostClient();
        ICarrierIntegration carrier = new RapidPostCarrierIntegration(client);

        var shipment = await carrier.CreateShipmentAsync(Request("order-42"));
        var label = await carrier.GetLabelAsync(shipment.TrackingNumber);

        Assert.Equal("RP-order-42", shipment.TrackingNumber);
        Assert.False(string.IsNullOrWhiteSpace(label.LabelBase64));
        Assert.Equal(1, client.CreateConsignmentRequestCount);
        Assert.Equal(1, client.GetLabelRequestCount);
    }

    [Fact]
    public async Task Valid_signature_is_accepted()
    {
        var client = new FakeRapidPostClient(secret: "shared-secret");
        ICarrierIntegration carrier = new RapidPostCarrierIntegration(client, secret: "shared-secret");

        var result = await carrier.CreateShipmentAsync(Request("order-1"));

        Assert.Equal("RP-order-1", result.TrackingNumber);
    }

    [Fact]
    public async Task Wrong_signing_secret_is_rejected_as_unauthorized()
    {
        // Client and fake are provisioned with different secrets, so every
        // signature the client produces will fail the fake's verification -
        // proving the fake genuinely checks the signature rather than
        // accepting any request that merely carries one.
        var client = new FakeRapidPostClient(secret: "server-secret");
        ICarrierIntegration carrier = new RapidPostCarrierIntegration(client, secret: "wrong-secret");

        var ex = await Assert.ThrowsAsync<CarrierException>(() => carrier.CreateShipmentAsync(Request("order-2")));

        Assert.Equal(CarrierErrorType.Unauthorized, ex.ErrorType);
    }
}
