using System.Security.Cryptography;
using Tmds.DBus.Protocol;

namespace LaunchLess.Platform.Linux;

internal sealed class LinuxSecretService
{
    private const string Service = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string ServiceInterface = "org.freedesktop.Secret.Service";
    private const string CollectionInterface = "org.freedesktop.Secret.Collection";
    private const string ItemInterface = "org.freedesktop.Secret.Item";
    private const string ApplicationId = "io.github.maualc.LaunchLess";
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(2);

    public async Task<byte[]?> TryGetKeyAsync(bool create, CancellationToken ct)
    {
        if (DBusAddress.Session is not { Length: > 0 } address) return null;
        using var bus = new DBusConnection(address);
        try
        {
            await bus.ConnectAsync().AsTask().WaitAsync(CallLimit, ct).ConfigureAwait(false);
            var matches = await bus.CallMethodAsync(SearchItems(bus), static (message, _) =>
            {
                var reader = message.GetBodyReader();
                return (Unlocked: reader.ReadArrayOfObjectPath(), Locked: reader.ReadArrayOfObjectPath());
            }).WaitAsync(CallLimit, ct).ConfigureAwait(false);

            var unlocked = matches.Unlocked;
            if (unlocked.Length == 0 && matches.Locked.Length > 0)
            {
                var unlockResult = await bus.CallMethodAsync(UnlockItems(bus, matches.Locked), static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (Unlocked: reader.ReadArrayOfObjectPath(), Prompt: reader.ReadObjectPathAsString());
                }).WaitAsync(CallLimit, ct).ConfigureAwait(false);
                if (unlockResult.Unlocked.Length > 0)
                    unlocked = unlockResult.Unlocked;
                else
                    return null;
            }

            if (unlocked.Length == 0 && !create) return null;

            var session = await bus.CallMethodAsync(OpenSession(bus), static (message, _) =>
            {
                var reader = message.GetBodyReader();
                reader.ReadVariantValue();
                return reader.ReadObjectPathAsString();
            }).WaitAsync(CallLimit, ct).ConfigureAwait(false);

            if (unlocked.Length > 0)
            {
                return await bus.CallMethodAsync(GetSecret(bus, unlocked[0].ToString(), session), static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    reader.AlignStruct();
                    reader.ReadObjectPath();
                    reader.ReadArrayOfByte();
                    var key = reader.ReadArrayOfByte();
                    if (key.Length == 32) return key;
                    CryptographicOperations.ZeroMemory(key);
                    throw new CryptographicException("The LaunchLess keyring entry is invalid.");
                }).WaitAsync(CallLimit, ct).ConfigureAwait(false);
            }

            var collection = await bus.CallMethodAsync(DefaultCollection(bus), static (message, _) =>
                message.GetBodyReader().ReadObjectPathAsString()).WaitAsync(CallLimit, ct).ConfigureAwait(false);
            if (collection == "/") return null;
            var generated = RandomNumberGenerator.GetBytes(32);
            var persisted = false;
            try
            {
                var result = await bus.CallMethodAsync(CreateItem(bus, collection, session, generated), static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (Item: reader.ReadObjectPathAsString(), Prompt: reader.ReadObjectPathAsString());
                }).WaitAsync(CallLimit, ct).ConfigureAwait(false);
                persisted = result.Item != "/" && result.Prompt == "/";
                return persisted ? generated : null;
            }
            finally
            {
                if (!persisted) CryptographicOperations.ZeroMemory(generated);
            }
        }
        catch (Exception error) when (error is DBusErrorReplyException or DBusConnectionException or DBusConnectFailedException
            or IOException or TimeoutException)
        {
            return null;
        }
    }

    private static MessageBuffer SearchItems(DBusConnection bus)
    {
        var writer = bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(Service, ServicePath, ServiceInterface, "SearchItems", "a{ss}");
            WriteAttributes(ref writer);
            return writer.CreateMessage();
        }
        finally { writer.Dispose(); }
    }

    private static MessageBuffer UnlockItems(DBusConnection bus, ObjectPath[] paths)
    {
        var writer = bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(Service, ServicePath, ServiceInterface, "Unlock", "ao");
            var arr = writer.WriteArrayStart(DBusType.ObjectPath);
            foreach (var p in paths) writer.WriteObjectPath(p);
            writer.WriteArrayEnd(arr);
            return writer.CreateMessage();
        }
        finally { writer.Dispose(); }
    }

    private static MessageBuffer OpenSession(DBusConnection bus)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, ServicePath, ServiceInterface, "OpenSession", "sv");
        writer.WriteString("plain");
        writer.WriteVariantString("");
        return writer.CreateMessage();
    }

    private static MessageBuffer GetSecret(DBusConnection bus, string item, string session)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, item, ItemInterface, "GetSecret", "o");
        writer.WriteObjectPath(session);
        return writer.CreateMessage();
    }

    private static MessageBuffer DefaultCollection(DBusConnection bus)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, ServicePath, ServiceInterface, "ReadAlias", "s");
        writer.WriteString("default");
        return writer.CreateMessage();
    }

    private static MessageBuffer CreateItem(DBusConnection bus, string collection, string session, byte[] key)
    {
        var writer = bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(Service, collection, CollectionInterface, "CreateItem", "a{sv}(oayays)b");
            var properties = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("org.freedesktop.Secret.Item.Label");
            writer.WriteVariantString("LaunchLess master key");
            writer.WriteDictionaryEntryStart();
            writer.WriteString("org.freedesktop.Secret.Item.Attributes");
            writer.WriteSignature("a{ss}");
            WriteAttributes(ref writer);
            writer.WriteDictionaryEnd(properties);
            writer.WriteStructureStart();
            writer.WriteObjectPath(session);
            writer.WriteArray(Array.Empty<byte>());
            writer.WriteArray(key);
            writer.WriteString("application/octet-stream");
            writer.WriteBool(false);
            return writer.CreateMessage();
        }
        finally { writer.Dispose(); }
    }

    private static void WriteAttributes(ref MessageWriter writer)
    {
        var attributes = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("application");
        writer.WriteString(ApplicationId);
        writer.WriteDictionaryEntryStart();
        writer.WriteString("purpose");
        writer.WriteString("master-key-v1");
        writer.WriteDictionaryEnd(attributes);
    }
}
