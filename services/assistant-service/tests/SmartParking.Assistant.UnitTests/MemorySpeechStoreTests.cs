using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartParking.Assistant.Application.Configuration;
using SmartParking.Assistant.Infrastructure.Speech;

namespace SmartParking.Assistant.UnitTests;

public class MemorySpeechStoreTests
{
    private static MemorySpeechStore Store() => new(new MemoryCache(new MemoryCacheOptions()), Options.Create(new TtsOptions()));

    [Fact]
    public void A_reply_is_played_only_for_the_caller_it_was_issued_to()
    {
        // Arrange
        var store = Store();
        var id = store.Register("Biển số 51F-654.32 đang đỗ ở ô G-D07.", "10.0.0.5");

        // Act + Assert
        Assert.Equal("Biển số 51F-654.32 đang đỗ ở ô G-D07.", store.GetText(id, "10.0.0.5"));
        Assert.Null(store.GetText(id, "10.0.0.9"));
        Assert.Null(store.GetText(id));
    }
}
