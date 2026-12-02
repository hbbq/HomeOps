using HomeOps.Api.Displays.Physical;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class DisplaySessionReceiptStoreTests
{
    [Fact]
    public void ReopensAtomicReceiptForMatchingConfigurationAndClearsIt()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"display-receipt-{Guid.NewGuid():N}");
        try
        {
            var receipt = new DisplaySessionReceipt("session-123", new string('a', 32), new string('b', 32), 7);
            var store = new DisplaySessionReceiptStore(path, "receiver-a", NullLogger.Instance);
            Assert.Null(store.Load());
            store.Save(receipt);

            var reopened = new DisplaySessionReceiptStore(path, "receiver-a", NullLogger.Instance);
            Assert.Equal(receipt, reopened.Load());
            Assert.Null(new DisplaySessionReceiptStore(path, "receiver-b", NullLogger.Instance).Load());

            reopened.Save(receipt with { Sequence = 9 });
            Assert.Equal(9, store.Load()?.Sequence);
            Assert.Single(Directory.GetFiles(path));

            reopened.Save(null);
            Assert.Null(store.Load());
            Assert.Empty(Directory.GetFiles(path));
        }
        finally
        {
            File.Delete(Path.Combine(path, "cast-session.v1.json"));
            if (Directory.Exists(path))
                Directory.Delete(path);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MalformedOrOversizedReceiptIsIgnored(bool oversized)
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"display-receipt-{Guid.NewGuid():N}");
        var file = Path.Combine(path, "cast-session.v1.json");
        Directory.CreateDirectory(path);
        try
        {
            File.WriteAllText(file, oversized ? new string('#', 1025) : "{");
            var store = new DisplaySessionReceiptStore(path, "receiver-a", NullLogger.Instance);
            Assert.Null(store.Load());
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(path);
        }
    }
}
