using DuckDB.EFCoreProvider.Infrastructure.Internal;
using DuckDB.NET.Data;
using System.Runtime.CompilerServices;

namespace DuckDB.EFCoreProvider.Storage.Internal;

/// <summary>
///     Shares one in-memory DuckDB host instance among the connections a process opens to the same local DuckLake
///     metadata file.
/// </summary>
/// <remarks>
///     <para>
///         A DuckDB metadata file supports a single client. A plain <c>:memory:</c> data source gives every
///         connection its own DuckDB instance, so concurrent contexts in one process would each attach the file
///         independently: their transactions would not see each other, DuckLake could not detect their conflicts,
///         and the metadata could be corrupted. Every connection for a host is instead a duplicate of one anchor
///         connection, so they all share the instance and its single attachment.
///     </para>
///     <para>
///         A host lives while any connection created from it is undisposed. The last disposal closes the anchor,
///         which releases the instance and the metadata file.
///     </para>
/// </remarks>
internal static class DuckLakeLocalCatalogHosts
{
    private static readonly Dictionary<string, Host> Hosts =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly Lock HostsLock = new();

    private static readonly ConditionalWeakTable<DuckDBConnection, Host> ConnectionHosts = new();

    /// <summary>
    ///     Creates a closed connection on the host for <paramref name="key" />, starting the host from
    ///     <paramref name="anchorConnectionString" />, an unshared in-memory data source, when it is not running.
    ///     The connection holds the host until it is disposed.
    /// </summary>
    public static DuckDBConnection CreateConnection(string key, string anchorConnectionString)
    {
        Host host;
        DuckDBConnection connection;
        lock (HostsLock)
        {
            if (!Hosts.TryGetValue(key, out host!))
            {
                var anchor = new DuckDBConnection(anchorConnectionString);
                anchor.Open();
                host = new Host(key, anchor);
                Hosts.Add(key, host);
            }

            try
            {
                connection = host.Anchor.Duplicate();
            }
            catch
            {
                if (host.Leases == 0)
                {
                    Hosts.Remove(key);
                    host.Anchor.Dispose();
                }

                throw;
            }

            host.Leases++;
        }

        ConnectionHosts.AddOrUpdate(connection, host);
        var released = 0;
        connection.Disposed += (_, _) =>
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                Release(host);
            }
        };

        return connection;
    }

    /// <summary>
    ///     Returns the shared host <paramref name="connection" /> belongs to, or <see langword="null" /> when the
    ///     connection was not created by a shared host.
    /// </summary>
    public static Host? GetHost(DuckDBConnection connection)
        => ConnectionHosts.TryGetValue(connection, out var host) ? host : null;

    private static void Release(Host host)
    {
        lock (HostsLock)
        {
            if (--host.Leases > 0)
            {
                return;
            }

            Hosts.Remove(host.Key);
            host.Anchor.Dispose();
        }
    }

    /// <summary>A shared host instance and the catalog attachments the provider made on it.</summary>
    internal sealed class Host(string key, DuckDBConnection anchor)
    {
        // Profiles this host attached, by alias. Guarded by AttachGate.
        private readonly Dictionary<string, DuckLakeOptions> _attachments = new(StringComparer.OrdinalIgnoreCase);

        public string Key { get; } = key;

        public DuckDBConnection Anchor { get; } = anchor;

        /// <summary>
        ///     Serialises the check-then-attach of the catalog: two connections that both find it unattached would
        ///     otherwise both run ATTACH, and the second would fail on the existing alias.
        /// </summary>
        public SemaphoreSlim AttachGate { get; } = new(1, 1);

        public int Leases { get; set; }

        /// <summary>
        ///     Whether this host attached <paramref name="profile" /> itself, so an existing attachment under its alias
        ///     can be reused without verifying it against the database. Call only while holding <see cref="AttachGate" />.
        /// </summary>
        public bool Attached(DuckLakeOptions profile)
            => _attachments.TryGetValue(profile.CatalogName, out var attached) && Normalize(attached) == Normalize(profile);

        /// <summary>Records profiles this host has attached. Call only while holding <see cref="AttachGate" />.</summary>
        public void RecordAttached(IEnumerable<DuckLakeOptions> profiles)
        {
            foreach (var profile in profiles)
            {
                _attachments[profile.CatalogName] = profile;
            }
        }

        private static DuckLakeOptions Normalize(DuckLakeOptions profile)
            => profile with { AdditionalCatalogs = Array.Empty<DuckLakeOptions>() };
    }
}