using Tmds.DBus.Protocol;

namespace LoupixDeck.Plugin.LinuxPower;

/// <summary>
/// Writes the arguments of a D-Bus method call. A delegate is needed because
/// <see cref="MessageWriter"/> is a ref struct and cannot be a generic type argument.
/// </summary>
internal delegate void ArgumentWriter(ref MessageWriter writer);

/// <summary>
/// One D-Bus connection that is opened on first use and opened again after it was lost.
/// This is the only type that sends messages; the services above it only name what to call.
/// </summary>
internal sealed class Bus(string? address, string name) : IDisposable
{
    public const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _state = new();
    private DBusConnection? _connection;
    private bool _disposed;

    public static Bus System() => new(DBusAddress.System, "system");

    public static Bus Session() => new(DBusAddress.Session, "session");

    /// <summary>Raised when an open connection was lost. Everything tied to it, such as an inhibitor, is gone.</summary>
    public event Action? Disconnected;

    public async Task CallAsync(
        string destination,
        string path,
        string @interface,
        string member,
        string? signature = null,
        ArgumentWriter? arguments = null,
        TimeSpan? timeout = null)
    {
        DBusConnection connection = await ConnectionAsync().ConfigureAwait(false);
        MessageBuffer message = CreateCall(connection, destination, path, @interface, member, signature, arguments);
        await connection.CallMethodAsync(message).WaitAsync(timeout ?? DefaultTimeout).ConfigureAwait(false);
    }

    public async Task<T> CallAsync<T>(
        string destination,
        string path,
        string @interface,
        string member,
        MessageValueReader<T> reader,
        string? signature = null,
        ArgumentWriter? arguments = null)
    {
        DBusConnection connection = await ConnectionAsync().ConfigureAwait(false);
        MessageBuffer message = CreateCall(connection, destination, path, @interface, member, signature, arguments);
        return await connection.CallMethodAsync(message, reader, null).WaitAsync(DefaultTimeout).ConfigureAwait(false);
    }

    /// <summary>Reads every property of an interface.</summary>
    public Task<Dictionary<string, VariantValue>> GetAllAsync(string destination, string path, string @interface) =>
        CallAsync(
            destination,
            path,
            PropertiesInterface,
            "GetAll",
            static (message, _) => message.GetBodyReader().ReadDictionaryOfStringToVariantValue(),
            "s",
            (ref MessageWriter writer) => writer.WriteString(@interface));

    /// <summary>Writes a string property.</summary>
    public Task SetStringAsync(string destination, string path, string @interface, string property, string value) =>
        CallAsync(
            destination,
            path,
            PropertiesInterface,
            "Set",
            "ssv",
            (ref MessageWriter writer) =>
            {
                writer.WriteString(@interface);
                writer.WriteString(property);
                writer.WriteVariantString(value);
            });

    public void Dispose()
    {
        DBusConnection? connection;
        lock (_state)
        {
            _disposed = true;
            connection = _connection;
            _connection = null;
        }
        connection?.Dispose();
    }

    private async Task<DBusConnection> ConnectionAsync()
    {
        DBusConnection? current = Volatile.Read(ref _connection);
        if (current != null)
            return current;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection != null)
                return _connection;
            if (string.IsNullOrEmpty(address))
                throw new InvalidOperationException($"No address for the {name} bus.");

            DBusConnection connection = new(address);
            try
            {
                await connection.ConnectAsync().ConfigureAwait(false);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
            lock (_state)
                _connection = connection;
            _ = WatchAsync(connection);
            return connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WatchAsync(DBusConnection connection)
    {
        try
        {
            await connection.DisconnectedAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection ended either way; the next call opens a new one.
        }

        bool lost;
        lock (_state)
        {
            lost = !_disposed && ReferenceEquals(_connection, connection);
            if (lost)
                _connection = null;
        }
        connection.Dispose();
        if (lost)
            Disconnected?.Invoke();
    }

    private static MessageBuffer CreateCall(
        DBusConnection connection,
        string destination,
        string path,
        string @interface,
        string member,
        string? signature,
        ArgumentWriter? arguments)
    {
        MessageWriter writer = connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination, path, @interface, member, signature);
            arguments?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }
}
