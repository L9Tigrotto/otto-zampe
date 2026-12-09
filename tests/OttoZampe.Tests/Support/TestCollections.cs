namespace OttoZampe.Tests;

// Classes that create TempDir/SQLite databases call SqliteConnection.ClearAllPools(), which is process-global.
// Grouping them in one collection prevents cross-class pool clearing while another test holds a connection.
[CollectionDefinition(Name)]
public sealed class SqliteTempDirCollection
{
    public const string Name = "SqliteTempDir";
}
