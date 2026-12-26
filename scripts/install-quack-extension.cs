#:package Skuirrels.DuckDB.NET.Data.Full
#:property TargetFrameworks=
#:property TargetFramework=net10.0
#:property PublishAot=false

// Downloads the published Quack extension into the given directory and prints the path of the binary.
// The provider's own driver runs INSTALL, so the build always matches the DuckDB version that driver bundles.

using DuckDB.NET.Data;

if (args is not [var directory])
{
    Console.Error.WriteLine("Usage: dotnet run scripts/install-quack-extension.cs -- <directory>");
    return 2;
}

using var connection = new DuckDBConnection("Data Source=:memory:");
connection.Open();
using var command = connection.CreateCommand();

// LOAD on a connection that rejects unsigned extensions verifies DuckDB's signature on the download.
command.CommandText = $"SET extension_directory = '{Path.GetFullPath(directory).Replace("'", "''")}'; INSTALL quack; LOAD quack;";
command.ExecuteNonQuery();

command.CommandText = "SELECT version(), extension_version, install_path FROM duckdb_extensions() WHERE extension_name = 'quack'";
using var reader = command.ExecuteReader();
reader.Read();
Console.Error.WriteLine($"Installed Quack {reader.GetString(1)} for DuckDB {reader.GetString(0)}.");
Console.WriteLine(reader.GetString(2));
return 0;
