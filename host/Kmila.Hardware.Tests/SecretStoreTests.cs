using Kmila.Hardware.Protocol;
using Kmila.Hardware.Secrets;
using Xunit;

namespace Kmila.Hardware.Tests;

/// <summary>Where this PC keeps its pairing keys (docs/SEGURIDAD.md).</summary>
public class SecretStoreTests
{
    [Fact]
    public void Memory_keeps_replaces_and_forgets_a_key()
    {
        var store = new InMemorySecretStore();
        var first = LinkAuth.NewKey();
        var second = LinkAuth.NewKey();
        store.Write("kmila-a1b2c3", first);
        store.Write("kmila-a1b2c3", second);
        Assert.True(store.Read("kmila-a1b2c3")!.SequenceEqual(second), "writing again replaces the key.");
        Assert.True(store.Delete("kmila-a1b2c3") && store.Read("kmila-a1b2c3") is null && !store.Delete("kmila-a1b2c3"),
            "delete forgets it once; a second delete finds nothing.");
    }

    [Fact]
    public void A_stored_secret_that_is_not_a_key_is_refused_with_what_to_do()
    {
        var ex = Assert.Throws<SecretStoreException>(() => SecretStores.Decode("hunter2", "kmila-a1b2c3", "the test store"));
        Assert.True(ex.Message.Contains("kmila-a1b2c3", StringComparison.Ordinal) && ex.Message.Contains("pair again", StringComparison.Ordinal),
            $"a foreign secret must name the board and say to pair again; got: {ex.Message}");
        Assert.True(!ex.Message.Contains("hunter2", StringComparison.Ordinal), "the message must never show the secret.");
    }

    [MacOnlyFact]
    public void The_macos_keychain_keeps_and_forgets_a_key()
    {
        var store = SecretStores.ForThisSystem();
        string account = $"kmila-test-{Guid.NewGuid():N}"[..20];
        var key = LinkAuth.NewKey();
        try
        {
            store.Write(account, key);
            Assert.True(store.Read(account) is { } back && back.SequenceEqual(key), $"{store.Name} must give back the key of {account}.");
            Assert.True(store.Delete(account), $"{store.Name} must forget {account}.");
            Assert.True(store.Read(account) is null && !store.Delete(account), $"after forgetting {account} there is nothing left.");
        }
        finally
        {
            store.Delete(account); // never leave a test key in the user's keychain
        }
    }

    public sealed class MacOnlyFactAttribute : FactAttribute
    {
        public MacOnlyFactAttribute()
        {
            if (!OperatingSystem.IsMacOS())
                Skip = "the macOS keychain exists only on macOS (Linux: Secret Service; Windows: Credential Manager, untested for now).";
        }
    }
}
