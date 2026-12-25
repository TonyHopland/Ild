using System.Reflection;
using ILD.Data.Entities;
using ILD.WorkItemServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace ILD.Tests.RepositoryRules;

/// <summary>
/// Migrations are scaffolded, never written. The suite creates its databases from the model, so a migration
/// that does something else than the model change it is named for would first be seen in production.
/// </summary>
public sealed class MigrationRuleTests
{
    private const string Scaffold = "Scaffold it: `dotnet ef migrations add <Name> --project {0}`. Only migrationBuilder.Sql may be added by hand.";

    private static DbContext Core() => new ILD.Data.DesignTimeDbContextFactory().CreateDbContext([]);
    private static DbContext WorkItems() => new ILD.WorkItemServer.DesignTimeDbContextFactory().CreateDbContext([]);

    public static TheoryData<string> Projects => ["ILD.Data", "ILD.WorkItemServer"];

    private static DbContext Context(string project) => project == "ILD.Data" ? Core() : WorkItems();

    [Theory]
    [MemberData(nameof(Projects))]
    public void The_model_has_no_change_that_lacks_a_migration(string project)
    {
        using var db = Context(project);
        Assert.False(db.Database.HasPendingModelChanges(), $"The {project} model changed and no migration carries it. " + string.Format(Scaffold, project));
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void Every_migration_does_what_scaffolding_its_model_change_gives(string project)
    {
        using var db = Context(project);
        var assembly = db.GetService<IMigrationsAssembly>();
        var differ = db.GetService<IMigrationsModelDiffer>();
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var violations = new List<string>();

        IRelationalModel? before = null;
        foreach (var (id, type) in assembly.Migrations.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            var migration = assembly.CreateMigration(type, db.Database.ProviderName!);
            var after = initializer.Initialize(migration.TargetModel, designTime: true).GetRelationalModel();
            var scaffolded = differ.GetDifferences(before, after).SelectMany(Describe).Order(StringComparer.Ordinal).ToList();
            var written = migration.UpOperations.Where(o => o is not SqlOperation).SelectMany(Describe).Order(StringComparer.Ordinal).ToList();
            violations.AddRange(scaffolded.Except(written).Select(o => $"{id} lacks: {o}"));
            violations.AddRange(written.Except(scaffolded).Select(o => $"{id} adds: {o}"));
            before = after;
        }

        RepositoryFiles.AssertNone(violations, string.Format(Scaffold, project));
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void Every_migration_class_is_one_EF_knows(string project)
    {
        using var db = Context(project);
        var known = db.GetService<IMigrationsAssembly>().Migrations.Values.Select(t => t.AsType()).ToHashSet();
        RepositoryFiles.AssertNone(
            db.GetService<IMigrationsAssembly>().Assembly.GetTypes()
                .Where(t => t.IsSubclassOf(typeof(Migration)) && !t.IsAbstract && !known.Contains(t))
                .Select(t => $"{t.Name} has no Designer file, so it would never run"),
            string.Format(Scaffold, project));
    }

    private static readonly string[] Compared =
    [
        "Name", "Table", "Column", "Columns", "ColumnType", "IsNullable", "MaxLength", "IsUnique", "IsDescending", "Filter", "DefaultValue", "DefaultValueSql",
        "ComputedColumnSql", "NewName", "NewTable", "PrincipalTable", "PrincipalColumns", "OnDelete", "Sql",
    ];

    /// <summary>One line per operation, and one per column, key and constraint inside a CreateTable.</summary>
    private static IEnumerable<string> Describe(MigrationOperation operation)
    {
        var values = operation.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => Compared.Contains(p.Name) && !(operation is CreateTableOperation && p.Name == "Columns"))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => (p.Name, Value: p.GetValue(operation)))
            .Where(p => p.Value is not null)
            .Select(p => $"{p.Name}={(p.Value is Array many ? string.Join('+', many.Cast<object>()) : p.Value)}");
        IEnumerable<MigrationOperation?> inside = operation is CreateTableOperation table
            ? [.. table.Columns, table.PrimaryKey, .. table.UniqueConstraints, .. table.ForeignKeys, .. table.CheckConstraints]
            : [];

        return inside.OfType<MigrationOperation>().SelectMany(Describe).Prepend($"{operation.GetType().Name} {string.Join(", ", values)}");
    }
}
