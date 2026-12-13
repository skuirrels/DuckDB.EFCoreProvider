using DuckDB.EFCoreProvider.Infrastructure.Internal;
using DuckDB.EFCoreProvider.Internal;
using DuckDB.EFCoreProvider.Metadata;
using DuckDB.EFCoreProvider.Metadata.Internal;
using DuckDB.EFCoreProvider.Migrations.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text;

namespace DuckDB.EFCoreProvider.Migrations;

/// <summary>
///     DuckDB-specific implementation of <see cref="MigrationsSqlGenerator" />.
/// </summary>
/// <remarks>
///     <para>
///         The service lifetime is <see cref="ServiceLifetime.Scoped" />. This means that each
///         <see cref="DbContext" /> instance will use its own instance of this service.
///         The implementation may depend on other services registered with any lifetime.
///         The implementation does not need to be thread-safe.
///     </para>
///     <para>
///         See <see href="https://aka.ms/efcore-docs-migrations">Database migrations</see>.
///     </para>
/// </remarks>
public class DuckDBMigrationsSqlGenerator : MigrationsSqlGenerator
{
    private readonly bool _migrationTableRebuilds;
    private readonly IDuckDBEngineCapabilities _capabilities;

    // Set while ALTER TABLE ... ADD COLUMN is rendered, the only statement whose default literal is capability-gated.
    private bool _renderingAddedColumn;

    /// <summary>
    ///     Creates a new instance of <see cref="DuckDBMigrationsSqlGenerator" />.
    /// </summary>
    /// <param name="dependencies">Parameter object containing dependencies for this service.</param>
    public DuckDBMigrationsSqlGenerator(MigrationsSqlGeneratorDependencies dependencies)
        : this(
            dependencies,
            DuckDBEngineCapabilities.FromOptions(
                dependencies.CurrentContext.Context.GetService<IDbContextOptions>()))
    {
    }

    public DuckDBMigrationsSqlGenerator(
        MigrationsSqlGeneratorDependencies dependencies,
        IDuckDBEngineCapabilities? capabilities)
        : base(dependencies)
    {
        var options = dependencies.CurrentContext.Context.GetService<IDbContextOptions>()
            .FindExtension<DuckDBOptionsExtension>();
        _migrationTableRebuilds = options?.MigrationTableRebuilds == true;
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
    }

    /// <inheritdoc />
    public override IReadOnlyList<MigrationCommand> Generate(
        IReadOnlyList<MigrationOperation> operations,
        IModel? model = null,
        MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default)
    {
        operations = DuckDBStructSchemaPlanner.OmitLogicalForeignKeyOperations(operations);
        ValidateUnsupportedOperations(operations, model);
        ValidateReferencedTableAlterations(operations, model);
        LogEngineSpecificStatements(operations);

        if (_capabilities.SupportsIndexes && _capabilities.SupportsSchemaConstraints)
        {
            return base.Generate(
                _migrationTableRebuilds ? RewriteConstraintOperations(operations, model) : operations,
                model,
                options);
        }

        CreateTableConstraintBackup[] tableBackups = _capabilities.SupportsSchemaConstraints
            ? []
            : operations.OfType<CreateTableOperation>()
                .Select(operation => new CreateTableConstraintBackup(
                    operation,
                    operation.PrimaryKey,
                    operation.UniqueConstraints.ToArray(),
                    operation.ForeignKeys.ToArray(),
                    operation.CheckConstraints.ToArray()))
                .ToArray();

        try
        {
            foreach (var backup in tableBackups)
            {
                backup.Operation.PrimaryKey = null;
                backup.Operation.UniqueConstraints.Clear();
                backup.Operation.ForeignKeys.Clear();
                backup.Operation.CheckConstraints.Clear();
            }

            var supportedOperations = operations.Where(IsSupportedOperation).ToArray();
            return base.Generate(
                _migrationTableRebuilds ? RewriteConstraintOperations(supportedOperations, model) : supportedOperations,
                model,
                options);
        }
        finally
        {
            foreach (var backup in tableBackups)
            {
                backup.Operation.PrimaryKey = backup.PrimaryKey;
                foreach (var constraint in backup.UniqueConstraints) backup.Operation.UniqueConstraints.Add(constraint);
                foreach (var constraint in backup.ForeignKeys) backup.Operation.ForeignKeys.Add(constraint);
                foreach (var constraint in backup.CheckConstraints) backup.Operation.CheckConstraints.Add(constraint);
            }
        }
    }

    private bool IsSupportedOperation(MigrationOperation operation)
    {
        if (!_capabilities.SupportsIndexes
            && operation is CreateIndexOperation or DropIndexOperation or RenameIndexOperation)
        {
            return false;
        }

        return _capabilities.SupportsSchemaConstraints
            || operation is not (AddPrimaryKeyOperation
                or DropPrimaryKeyOperation
                or AddForeignKeyOperation
                or DropForeignKeyOperation
                or AddUniqueConstraintOperation
                or DropUniqueConstraintOperation
                or AddCheckConstraintOperation
                or DropCheckConstraintOperation);
    }

    private void ValidateUnsupportedOperations(IReadOnlyList<MigrationOperation> operations, IModel? model)
    {
        if (!_capabilities.SupportsTableSchemaTransfer
            && operations.OfType<RenameTableOperation>().FirstOrDefault(IsSchemaTransfer) is { } transfer)
        {
            throw new NotSupportedException(
                DuckDBCapabilityErrorMessages.TableSchemaTransferNotSupported(transfer.Name, transfer.NewSchema!));
        }

        if (!_migrationTableRebuilds
            && operations.FirstOrDefault(operation => RequiresCapabilityRebuild(operation, model)) is ITableMigrationOperation rebuild)
        {
            throw new NotSupportedException(CapabilityRebuildRequired(rebuild, model));
        }

        var columnOperations = operations
            .SelectMany(operation => operation is CreateTableOperation table
                ? table.Columns.Cast<MigrationOperation>()
                : [operation])
            .OfType<ColumnOperation>()
            .ToArray();

        if (!_capabilities.SupportsSequences
            && (operations.Any(operation => operation is CreateSequenceOperation
                    or AlterSequenceOperation
                    or DropSequenceOperation
                    or RestartSequenceOperation
                    or RenameSequenceOperation)
                || columnOperations.Any(IsAutoIncrement)))
        {
            throw new NotSupportedException(
                DuckDBCapabilityErrorMessages.SequencesNotSupported);
        }

        if (!_capabilities.SupportsTypedAddColumnDefaults)
        {
            // A column added to a rebuilt table is copied with a typed SELECT expression, not rendered as ADD COLUMN.
            var rebuiltTables = _migrationTableRebuilds ? CapabilityRebuildTables(operations, model) : [];
            foreach (var column in operations.OfType<AddColumnOperation>()
                         .Where(column => column.DefaultValue is not null and not DBNull
                             && !rebuiltTables.Contains((column.Table, column.Schema))))
            {
                // Plans every default up front so an unsupported value fails before any SQL is generated.
                DuckDBUntypedDefaultLiteral.Plan(column.DefaultValue!, column.Table, column.Name);
            }
        }

        if (_capabilities.SupportsGeneratedColumns && _capabilities.SupportsSqlDefaultExpressions)
        {
            return;
        }

        var unsupportedColumn = columnOperations
            .FirstOrDefault(column => (!_capabilities.SupportsGeneratedColumns && column.ComputedColumnSql is not null)
                || (!_capabilities.SupportsSqlDefaultExpressions && column.DefaultValueSql is not null));
        if (unsupportedColumn is not null)
        {
            throw new NotSupportedException(
                DuckDBCapabilityErrorMessages.MigrationColumnNotSupported(
                    unsupportedColumn.Table,
                    unsupportedColumn.Name));
        }
    }

    private static bool IsSchemaTransfer(RenameTableOperation operation)
        => operation.NewSchema is not null && operation.NewSchema != operation.Schema;

    // Column changes the configured engine cannot apply in place but a table rebuild can: a type change that is not a
    // widening promotion, a required column added to an existing table, and a column that becomes required, where the
    // engine cannot SET NOT NULL reliably.
    private bool RequiresCapabilityRebuild(MigrationOperation operation, IModel? model)
        => operation switch
        {
            AlterColumnOperation alter => RequiresTypeConversion(alter, model) || RequiresSetNotNullRebuild(alter),
            AddColumnOperation add => !_capabilities.SupportsSetNotNullOnAddedColumns
                && !add.IsNullable
                && add.ComputedColumnSql is null,
            _ => false
        };

    private bool RequiresTypeConversion(AlterColumnOperation alter, IModel? model)
        => !_capabilities.SupportsColumnTypeConversions
            && DuckDBColumnTypePromotion.Classify(ResolveOldColumnType(alter.OldColumn), ResolveColumnType(alter, model))
            == DuckDBColumnTypeChange.Conversion;

    private bool RequiresSetNotNullRebuild(AlterColumnOperation alter)
        => !_capabilities.SupportsSetNotNullOnAddedColumns
            && alter.OldColumn.IsNullable
            && !alter.IsNullable
            && alter.ComputedColumnSql is null;

    // The tables whose rebuild also absorbs the migration's other column operations on them.
    private HashSet<(string Table, string? Schema)> CapabilityRebuildTables(
        IEnumerable<MigrationOperation> operations,
        IModel? model)
        => operations
            .Where(operation => RequiresCapabilityRebuild(operation, model))
            .Cast<ITableMigrationOperation>()
            .Select(operation => (operation.Table, operation.Schema))
            .ToHashSet();

    private static bool IsColumnShapeOperation(MigrationOperation operation)
        => operation is AddColumnOperation or AlterColumnOperation or DropColumnOperation or RenameColumnOperation;

    private string? ResolveColumnType(ColumnOperation operation, IModel? model)
        => operation.ColumnType
            ?? (operation.ClrType is null
                ? null
                : GetColumnType(operation.Schema, operation.Table, operation.Name, operation, model));

    // The target model describes the new column, so an old column without a store type is resolved from its own facets
    // only. A column that still has no type is classified as a conversion.
    private string? ResolveOldColumnType(ColumnOperation oldColumn)
        => ResolveColumnType(oldColumn, model: null);

    private string CapabilityRebuildRequired(ITableMigrationOperation operation, IModel? model)
        => operation switch
        {
            AlterColumnOperation alter when RequiresTypeConversion(alter, model) =>
                $"The configured DuckDB engine can only widen column types in place, so it cannot change column "
                + $"'{alter.Table}.{alter.Name}' from '{ResolveOldColumnType(alter.OldColumn) ?? "an unknown type"}' to "
                + $"'{ResolveColumnType(alter, model)}'. Enable opt-in table rebuilds with "
                + "UseDuckDB(options => options.EnableMigrationTableRebuilds()) to recreate the table with the new type, "
                + "or add a new column and copy the data explicitly.",
            AlterColumnOperation alter =>
                $"The configured DuckDB engine cannot make column '{alter.Table}.{alter.Name}' required in place: it "
                + "cannot SET NOT NULL reliably on an existing column. Enable opt-in table rebuilds with "
                + "UseDuckDB(options => options.EnableMigrationTableRebuilds()) to recreate the table with the column "
                + "required (existing NULL values take the migration's default value), or keep the property optional.",
            AddColumnOperation add =>
                $"The configured DuckDB engine cannot add the required column '{add.Table}.{add.Name}' to an existing "
                + "table: it rejects ADD COLUMN ... NOT NULL and cannot SET NOT NULL on a column added after the table "
                + "was created. Enable opt-in table rebuilds with "
                + "UseDuckDB(options => options.EnableMigrationTableRebuilds()) to recreate the table with the column, "
                + "or make the property optional.",
            _ => throw new InvalidOperationException($"Unexpected rebuild operation '{operation.GetType().Name}'.")
        };

    /// <summary>
    ///     Rejects in-place alterations that DuckDB refuses on a table referenced by another table's foreign key.
    ///     Only the forms that the engine capabilities enable are checked, because engines without them reject
    ///     these operations earlier for every table.
    /// </summary>
    private void ValidateReferencedTableAlterations(IReadOnlyList<MigrationOperation> operations, IModel? model)
    {
        if (model is null
            || !_capabilities.SupportsAddUniqueConstraint && !_capabilities.SupportsAddColumnConstraints)
        {
            return;
        }

        for (var index = 0; index < operations.Count; index++)
        {
            var operation = operations[index];
            var rejected = operation switch
            {
                AddUniqueConstraintOperation when _capabilities.SupportsAddUniqueConstraint => true,
                AddColumnOperation { IsNullable: false } when _capabilities.SupportsAddColumnConstraints => true,
                _ => false
            };
            if (!rejected)
            {
                continue;
            }

            var target = (ITableMigrationOperation)operation;
            var table = model.GetRelationalModel().FindTable(target.Table, target.Schema);
            var referencingConstraint = table?.ReferencingForeignKeyConstraints.FirstOrDefault(constraint =>
                constraint.Table != table && ExistsBefore(constraint, operations, index));
            if (referencingConstraint is null)
            {
                continue;
            }

            throw new NotSupportedException(
                $"DuckDB cannot apply {operation.GetType().Name} to table '{target.Table}' because table "
                + $"'{referencingConstraint.Table.Name}' references it through foreign key '{referencingConstraint.Name}'. "
                + "DuckDB rejects this ALTER TABLE form on a referenced table, and a table rebuild cannot drop a "
                + "referenced table either. Remove the referencing foreign keys first, or make the change before "
                + "the dependent tables are created.");
        }
    }

    /// <summary>
    ///     A foreign key exists when an operation runs unless this migration creates its table or adds the key
    ///     afterwards.
    /// </summary>
    private static bool ExistsBefore(
        IForeignKeyConstraint constraint,
        IReadOnlyList<MigrationOperation> operations,
        int index)
    {
        for (var later = index + 1; later < operations.Count; later++)
        {
            switch (operations[later])
            {
                case CreateTableOperation createTable
                    when createTable.Name == constraint.Table.Name && createTable.Schema == constraint.Table.Schema:
                case AddForeignKeyOperation addForeignKey
                    when addForeignKey.Name == constraint.Name && addForeignKey.Table == constraint.Table.Name:
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Migration SQL depends on the native engine loaded when it is generated. Scripts produced on a DuckDB 2.0
    ///     host can contain statements that DuckDB 1.5 rejects, so the generator records when it emits them.
    /// </summary>
    private void LogEngineSpecificStatements(IReadOnlyList<MigrationOperation> operations)
    {
        var engineSpecific = operations.FirstOrDefault(operation => operation switch
        {
            RestartSequenceOperation => _capabilities.SupportsSequenceSetValue,
            AddUniqueConstraintOperation => _capabilities.SupportsAddUniqueConstraint,
            AddColumnOperation column => _capabilities.SupportsAddColumnConstraints
                && (!column.IsNullable || column.DefaultValue is not null || column.DefaultValueSql is not null),
            _ => false
        });
        if (engineSpecific is null)
        {
            return;
        }

        Dependencies.MigrationsLogger.Logger.LogInformation(
            "DuckDB migration SQL for {Operation} uses a form that requires DuckDB 2.0 or later, because the loaded "
            + "native engine supports it. Apply scripts generated here only to DuckDB 2.0 or later databases.",
            engineSpecific.GetType().Name);
    }

    private static bool IsAutoIncrement(ColumnOperation column)
        => column[DuckDBAnnotationNames.ValueGenerationStrategy] is DuckDBValueGenerationStrategy.AutoIncrement;

    private sealed record CreateTableConstraintBackup(
        CreateTableOperation Operation,
        AddPrimaryKeyOperation? PrimaryKey,
        AddUniqueConstraintOperation[] UniqueConstraints,
        AddForeignKeyOperation[] ForeignKeys,
        AddCheckConstraintOperation[] CheckConstraints);

    /// <summary>
    ///     Throws because DuckDB does not support adding foreign keys in place.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="model">The target model which may be <see langword="null" /> if the operations exist without a model.</param>
    /// <param name="builder">The command builder to use to build the commands.</param>
    /// <param name="terminate">Indicates whether or not to terminate the command after generating SQL for the operation.</param>
    protected override void Generate(
        AddForeignKeyOperation operation,
        IModel? model,
        MigrationCommandListBuilder builder,
        bool terminate = true)
    {
        throw RebuildRequired(operation.Table, nameof(AddForeignKeyOperation));
    }

    /// <summary>
    ///     Throws because DuckDB does not support dropping foreign keys in place.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="model">The target model which may be <see langword="null" /> if the operations exist without a model.</param>
    /// <param name="builder">The command builder to use to build the commands.</param>
    /// <param name="terminate">Indicates whether or not to terminate the command after generating SQL for the operation.</param>
    protected override void Generate(
        DropForeignKeyOperation operation,
        IModel? model,
        MigrationCommandListBuilder builder,
        bool terminate = true)
    {
        throw RebuildRequired(operation.Table, nameof(DropForeignKeyOperation));
    }

    /// <summary>
    ///     Emits foreign keys declared as part of a newly created table.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="model">The target model which may be <see langword="null" /> if the operations exist without a model.</param>
    /// <param name="builder">The command builder to use to build the commands.</param>
    protected override void CreateTableForeignKeys(CreateTableOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        base.CreateTableForeignKeys(operation, model, builder);
    }

    /// <inheritdoc />
    protected override void ForeignKeyConstraint(
        AddForeignKeyOperation operation,
        IModel? model,
        MigrationCommandListBuilder builder)
    {
        var onUpdate = operation.OnUpdate;
        var onDelete = operation.OnDelete;
        try
        {
            operation.OnUpdate = NormalizeReferentialAction(operation.OnUpdate, operation.Name);
            operation.OnDelete = NormalizeReferentialAction(operation.OnDelete, operation.Name);
            base.ForeignKeyConstraint(operation, model, builder);
        }
        finally
        {
            operation.OnUpdate = onUpdate;
            operation.OnDelete = onDelete;
        }
    }

    private ReferentialAction NormalizeReferentialAction(
        ReferentialAction action,
        string? constraintName)
    {
        if (action is ReferentialAction.NoAction or ReferentialAction.Restrict)
        {
            return action;
        }

        Dependencies.MigrationsLogger.Logger.LogWarning(
            "DuckDB does not support {Action} for foreign key {ConstraintName}; the constraint is generated with NO ACTION. "
            + "Use EF client-side cascading with loaded dependants when required.",
            action,
            constraintName ?? "<unnamed>");
        return ReferentialAction.NoAction;
    }

    private IReadOnlyList<MigrationOperation> RewriteConstraintOperations(
        IReadOnlyList<MigrationOperation> operations,
        IModel? model)
    {
        // A capability rebuild recreates the table from the target model, so it also absorbs the migration's other
        // column changes on that table; the copy maps renamed columns and fills added or newly required ones.
        var capabilityTables = CapabilityRebuildTables(operations, model);
        var rebuildOperations = operations
            .Where(operation => IsConstraintAlterOperation(operation)
                || RequiresCapabilityRebuild(operation, model)
                || (IsColumnShapeOperation(operation)
                    && operation is ITableMigrationOperation column
                    && capabilityTables.Contains((column.Table, column.Schema))))
            .Cast<ITableMigrationOperation>()
            .GroupBy(operation => (operation.Table, operation.Schema))
            .ToDictionary(group => group.Key, group => group.Cast<MigrationOperation>().ToHashSet());

        if (rebuildOperations.Count == 0)
        {
            return operations;
        }

        if (model is null)
        {
            throw new NotSupportedException(
                "DuckDB table rebuilds require the target EF Core model. Generate the migration with a model or disable the rebuild option.");
        }

        var rebuildKeys = rebuildOperations.Keys.ToHashSet();
        var rebuildOperationSet = rebuildOperations.Values.SelectMany(group => group).ToHashSet();
        var mixedShapeOperation = operations
            .OfType<ITableMigrationOperation>()
            .FirstOrDefault(operation => rebuildKeys.Contains((operation.Table, operation.Schema))
                && IsColumnShapeOperation((MigrationOperation)operation)
                && !rebuildOperationSet.Contains((MigrationOperation)operation));
        if (mixedShapeOperation is not null)
        {
            throw new NotSupportedException(
                $"DuckDB cannot safely combine {mixedShapeOperation.GetType().Name} with a constraint table rebuild for "
                + $"'{mixedShapeOperation.Table}' in the same migration. Split the column and constraint changes into separate migrations.");
        }

        var operationTables = rebuildOperations
            .SelectMany(pair => pair.Value.Select(operation => (operation, pair.Key)))
            .ToDictionary(pair => pair.operation, pair => pair.Key);
        var emitted = new HashSet<(string Table, string? Schema)>();
        var rewritten = new List<MigrationOperation>();
        foreach (var operation in operations)
        {
            if ((TryGetIndexTable(operation, out var indexKey) || TryGetInPlaceUniqueConstraintTable(operation, out indexKey))
                && rebuildKeys.Contains(indexKey))
            {
                // The rebuilt table is recreated from the final model and all final indexes and unique
                // constraints are emitted once by AddTableRebuild. Retaining explicit index or in-place unique
                // constraint operations would duplicate or drop that state.
                continue;
            }

            if (!operationTables.TryGetValue(operation, out var key))
            {
                rewritten.Add(operation);
                continue;
            }

            if (emitted.Add(key))
            {
                var table = model.GetRelationalModel().FindTable(key.Table, key.Schema)
                    ?? throw new InvalidOperationException($"The target model does not contain table '{key.Table}'.");
                var tableOperations = operations
                    .Where(candidate => operationTables.TryGetValue(candidate, out var candidateKey) && candidateKey == key)
                    .ToArray();
                AddTableRebuild(rewritten, table, tableOperations);
            }
        }

        return rewritten;
    }

    private void AddTableRebuild(
        List<MigrationOperation> operations,
        ITable table,
        IReadOnlyList<MigrationOperation> tableOperations)
    {
        var plan = DuckDBStructSchemaPlanner.PlanTable(table);
        var backupName = $"__ef_rebuild_{table.Name}";
        var delimitedTable = Dependencies.SqlGenerationHelper.DelimitIdentifier(table.Name, table.Schema);
        var delimitedBackup = Dependencies.SqlGenerationHelper.DelimitIdentifier(backupName, table.Schema);

        operations.Add(new SqlOperation
        {
            Sql = $"CREATE TABLE {delimitedBackup} AS SELECT * FROM {delimitedTable}{Dependencies.SqlGenerationHelper.StatementTerminator}"
        });
        operations.Add(new DropTableOperation { Name = table.Name, Schema = table.Schema });

        var createTable = CreateTableOperationFrom(table, plan);
        operations.Add(createTable);

        // A new column without a default in its operation is left out, so it takes the rebuilt table's default.
        var copies = DuckDBTableRebuildCopyPlanner.Plan(plan.CopyColumnNames, tableOperations)
            .Where(copy => copy.SourceColumn is not null || copy.Fallback is not null)
            .ToArray();
        var columnList = string.Join(
            ", ",
            copies.Select(copy => Dependencies.SqlGenerationHelper.DelimitIdentifier(copy.TargetColumn)));
        var selectList = string.Join(", ", copies.Select(RenderCopyExpression));
        operations.Add(new SqlOperation
        {
            Sql = $"INSERT INTO {delimitedTable} ({columnList}) SELECT {selectList} FROM {delimitedBackup}{Dependencies.SqlGenerationHelper.StatementTerminator}"
        });
        operations.Add(new DropTableOperation { Name = backupName, Schema = table.Schema });

        if (!_capabilities.SupportsIndexes)
        {
            return;
        }

        foreach (var index in table.Indexes)
        {
            operations.Add(CreateIndexOperation.CreateFrom(index));
        }
    }

    private string RenderCopyExpression(DuckDBRebuildColumnCopy copy)
    {
        var source = copy.SourceColumn is null ? null : Dependencies.SqlGenerationHelper.DelimitIdentifier(copy.SourceColumn);
        if (copy.Fallback is null)
        {
            return source!;
        }

        var fallback = RenderFallbackValue(copy.Fallback);
        return source is null ? fallback : $"COALESCE({source}, {fallback})";
    }

    // The value EF scaffolds on the operation for existing rows. It is a SELECT expression, not a column default, so a
    // typed literal is valid on every profile.
    private string RenderFallbackValue(ColumnOperation operation)
    {
        if (operation.DefaultValueSql is { } sql)
        {
            return $"({sql})";
        }

        var value = operation.DefaultValue!;
        var typeMapping = (operation.ColumnType is { } columnType
                ? Dependencies.TypeMappingSource.FindMapping(value.GetType(), columnType)
                : null)
            ?? Dependencies.TypeMappingSource.GetMappingForValue(value);
        return typeMapping.GenerateSqlLiteral(value);
    }

    private CreateTableOperation CreateTableOperationFrom(
        ITable table,
        DuckDBTableRebuildPlan plan)
    {
        var operation = new CreateTableOperation
        {
            Name = plan.TableName,
            Schema = plan.Schema,
            Comment = plan.Comment
        };

        foreach (var column in plan.Columns)
        {
            operation.Columns.Add(CreateAddColumnOperation(plan, column));
        }

        operation.AddAnnotations(table.GetAnnotations());
        if (!_capabilities.SupportsSchemaConstraints)
        {
            return operation;
        }

        if (table.PrimaryKey is { } primaryKey)
        {
            operation.PrimaryKey = AddPrimaryKeyOperation.CreateFrom(primaryKey);
        }

        foreach (var foreignKey in plan.ForeignKeys)
        {
            operation.ForeignKeys.Add(AddForeignKeyOperation.CreateFrom(foreignKey));
        }

        foreach (var uniqueConstraint in table.UniqueConstraints.Where(constraint => !constraint.GetIsPrimaryKey()))
        {
            operation.UniqueConstraints.Add(AddUniqueConstraintOperation.CreateFrom(uniqueConstraint));
        }

        foreach (var checkConstraint in table.CheckConstraints)
        {
            operation.CheckConstraints.Add(AddCheckConstraintOperation.CreateFrom(checkConstraint));
        }

        return operation;
    }

    private AddColumnOperation CreateAddColumnOperation(
        DuckDBTableRebuildPlan table,
        DuckDBPhysicalColumnPlan column)
    {
        var operation = new AddColumnOperation
        {
            Name = column.Name,
            Table = table.TableName,
            Schema = table.Schema,
            ClrType = column.ClrType,
            ColumnType = column is DuckDBStructColumnPlan structColumn
                ? RenderStructStoreType(structColumn.Root)
                : column.StoreType,
            IsNullable = column.IsNullable,
            ComputedColumnSql = column.ComputedColumnSql
        };

        if (column is DuckDBScalarColumnPlan scalar)
        {
            operation.DefaultValue = scalar.DefaultValue;
            operation.DefaultValueSql = scalar.DefaultValueSql;
            operation.IsStored = scalar.IsStored;
            operation.Comment = scalar.Comment;
            operation.Collation = scalar.Collation;
            operation.AddAnnotations(
                scalar.Annotations.Select(annotation =>
                    new Annotation(annotation.Key, annotation.Value)));
        }

        return operation;
    }

    private bool IsConstraintAlterOperation(MigrationOperation operation)
        => operation is AddForeignKeyOperation or DropForeignKeyOperation
            or AddPrimaryKeyOperation or DropPrimaryKeyOperation
            or DropUniqueConstraintOperation
            or AddCheckConstraintOperation or DropCheckConstraintOperation
            || operation is AddUniqueConstraintOperation && !_capabilities.SupportsAddUniqueConstraint;

    private bool TryGetInPlaceUniqueConstraintTable(
        MigrationOperation operation,
        out (string Table, string? Schema) table)
    {
        if (operation is AddUniqueConstraintOperation addUniqueConstraint && _capabilities.SupportsAddUniqueConstraint)
        {
            table = (addUniqueConstraint.Table, addUniqueConstraint.Schema);
            return true;
        }

        table = default;
        return false;
    }

    private static bool TryGetIndexTable(
        MigrationOperation operation,
        out (string Table, string? Schema) table)
    {
        switch (operation)
        {
            case CreateIndexOperation createIndex:
                table = (createIndex.Table, createIndex.Schema);
                return true;
            case DropIndexOperation { Table: not null } dropIndex:
                table = (dropIndex.Table, dropIndex.Schema);
                return true;
            case RenameIndexOperation { Table: not null } renameIndex:
                table = (renameIndex.Table, renameIndex.Schema);
                return true;
            default:
                table = default;
                return false;
        }
    }

    private static NotSupportedException RebuildRequired(string table, string operation)
        => new(
            $"DuckDB cannot apply {operation} to table '{table}' in place. "
            + "Enable opt-in table rebuilds with UseDuckDB(options => options.EnableMigrationTableRebuilds()).");

    /// <summary>
    ///     Builds commands for the given <see cref="RenameTableOperation" />
    ///     by making calls on the given <see cref="MigrationCommandListBuilder" />.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="model">The target model which may be <see langword="null" /> if the operations exist without a model.</param>
    /// <param name="builder">The command builder to use to build the commands.</param>
    protected override void Generate(RenameTableOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        if (operation.NewSchema != null && operation.Schema != operation.NewSchema)
        {
            builder.Append("ALTER TABLE ").AppendLine(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema))
                .Append(" SET SCHEMA ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.NewSchema))
                .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
            EndStatement(builder, true);
        }

        if (operation.NewName != null && operation.Name != operation.NewName)
        {
            builder.Append("ALTER TABLE ").AppendLine(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema))
                .Append(" RENAME TO ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.NewName, operation.NewSchema));
            EndStatement(builder, true);
        }
    }

    /// <summary>
    ///     Builds commands for the given <see cref="DropIndexOperation" />
    ///     by making calls on the given <see cref="MigrationCommandListBuilder" />.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="model">The target model which may be <see langword="null" /> if the operations exist without a model.</param>
    /// <param name="builder">The command builder to use to build the commands.</param>
    /// <param name="terminate">Indicates whether or not to terminate the command after generating SQL for the operation.</param>
    protected override void Generate(DropIndexOperation operation, IModel? model, MigrationCommandListBuilder builder, bool terminate = true)
    {
        builder.Append("DROP INDEX ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name));

        if (terminate)
        {
            EndStatement(builder);
        }
    }

    /// <inheritdoc />
    protected override void Generate(CreateSequenceOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("CREATE SEQUENCE IF NOT EXISTS ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema));

        var typeMapping = Dependencies.TypeMappingSource.FindMapping(operation.ClrType)
            ?? throw new InvalidOperationException($"No type mapping found for sequence CLR type '{operation.ClrType}'.");

        builder
            .Append(" START WITH ")
            .Append(typeMapping.GenerateSqlLiteral(operation.StartValue));

        SequenceOptions(operation, model, builder);

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);

        EndStatement(builder, true);
    }

    /// <summary>
    ///     Restarts a sequence with <c>setval</c> when the engine supports it, because DuckDB has no
    ///     <c>ALTER SEQUENCE ... RESTART</c>. Otherwise the standard statement is emitted.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="model">The target model which may be <see langword="null" /> if the operations exist without a model.</param>
    /// <param name="builder">The command builder to use to build the commands.</param>
    protected override void Generate(RestartSequenceOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        var startValue = operation.StartValue ?? model?.FindSequence(operation.Name, operation.Schema)?.StartValue;
        if (!_capabilities.SupportsSequenceSetValue || startValue is null)
        {
            base.Generate(operation, model, builder);
            return;
        }

        // setval(..., false) leaves the sequence uncalled, so the next nextval returns startValue itself.
        builder
            .Append("SELECT setval(")
            .Append(DuckDBSequenceNameHelper.GenerateSequenceNameLiteral(operation.Name, operation.Schema))
            .Append(", ")
            .Append(Dependencies.TypeMappingSource.FindMapping(typeof(long))!.GenerateSqlLiteral(startValue.Value))
            .Append(", false)")
            .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);

        EndStatement(builder);
    }

    /// <inheritdoc />
    protected override void Generate(EnsureSchemaOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder.Append("CREATE SCHEMA IF NOT EXISTS ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name));
        EndStatement(builder);
    }

    /// <inheritdoc />
    protected override void Generate(
        CreateTableOperation operation,
        IModel? model,
        MigrationCommandListBuilder builder,
        bool terminate = true)
    {
        var structPlan = DuckDBStructSchemaPlanner.PlanCreateTable(operation);
        if (structPlan.HasStructColumns)
        {
            operation = ApplyCreateTablePlan(operation, structPlan);
        }

        foreach (var column in operation.Columns)
        {
            ConfigureAutoIncrementColumn(operation.Name, operation.Schema, column, model, builder);
        }

        base.Generate(operation, model, builder, terminate);

        if (!string.IsNullOrEmpty(operation.Comment))
        {
            Comment(builder, "TABLE", Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema), operation.Comment);
        }

        foreach (var addColumnOperation in operation.Columns.Where(c => c.Comment != null))
        {
            Comment(
                builder,
                "COLUMN",
                Dependencies.SqlGenerationHelper.DelimitIdentifier(addColumnOperation.Name, operation.Name),
                addColumnOperation.Comment);
        }
    }

    private CreateTableOperation ApplyCreateTablePlan(
        CreateTableOperation source,
        DuckDBCreateTableStructPlan plan)
    {
        var operation = new CreateTableOperation
        {
            Name = source.Name,
            Schema = source.Schema,
            Comment = source.Comment,
            PrimaryKey = source.PrimaryKey
        };
        operation.AddAnnotations(source.GetAnnotations());

        for (var ordinal = 0; ordinal < source.Columns.Count; ordinal++)
        {
            if (plan.TryGetReplacement(ordinal, out var structColumn))
            {
                operation.Columns.Add(new AddColumnOperation
                {
                    Name = structColumn.Name,
                    Table = source.Name,
                    Schema = source.Schema,
                    ClrType = typeof(object),
                    ColumnType = RenderStructStoreType(structColumn.Root),
                    IsNullable = structColumn.IsNullable
                });
            }
            else if (!plan.IsSuppressed(ordinal))
            {
                operation.Columns.Add(source.Columns[ordinal]);
            }
        }

        operation.ForeignKeys.AddRange(plan.ForeignKeys);
        operation.UniqueConstraints.AddRange(source.UniqueConstraints);
        operation.CheckConstraints.AddRange(source.CheckConstraints);
        return operation;
    }

    private string RenderStructStoreType(DuckDBStructSchemaFieldPlan node)
    {
        var builder = new StringBuilder("STRUCT(");
        for (var i = 0; i < node.Children.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            var child = node.Children[i];
            builder.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(child.FieldName!))
                .Append(' ')
                .Append(child.IsLeaf ? child.StoreType : RenderStructStoreType(child));
        }

        return builder.Append(')').ToString();
    }

    /// <inheritdoc />
    protected override void Generate(AlterTableOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        base.Generate(operation, model, builder);

        if (operation.OldTable.Comment != operation.Comment)
        {
            Comment(
                builder,
                "TABLE",
                Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema),
                operation.Comment);
        }
    }

    /// <inheritdoc />
    protected override void Generate(AlterColumnOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        DuckDBStructSchemaPlanner.ValidateStandaloneColumnOperation(operation, "alter");
        DuckDBStructSchemaPlanner.ValidateStandaloneColumnOperation(operation.OldColumn, "alter");

        if (operation.OldColumn.ColumnType != operation.ColumnType)
        {
            builder.Append("ALTER TABLE ").AppendLine(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
                .Append("ALTER ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
                .Append(" TYPE ").Append(RequireColumnType(operation))
                .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
            EndStatement(builder);
        }

        if (operation.OldColumn.IsNullable && !operation.IsNullable)
        {
            builder.Append("ALTER TABLE ").AppendLine(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
                .Append("ALTER ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
                .Append(" SET NOT NULL")
                .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
            EndStatement(builder);
        }

        if (!operation.OldColumn.IsNullable && operation.IsNullable)
        {
            builder.Append("ALTER TABLE ").AppendLine(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
                .Append("ALTER ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
                .Append(" DROP NOT NULL")
                .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
            EndStatement(builder);
        }

        if (operation.OldColumn.ComputedColumnSql != operation.ComputedColumnSql)
        {
            Generate(new DropColumnOperation
            {
                Name = operation.Name,
                Schema = operation.Schema,
                Table = operation.Table,
            }, model, builder);

            Generate(
                new AddColumnOperation
                {
                    Name = operation.Name,
                    Schema = operation.Schema,
                    Table = operation.Table,
                    ColumnType = operation.ColumnType,
                    IsNullable = operation.IsNullable,
                    ComputedColumnSql = operation.ComputedColumnSql,
                    IsStored = operation.IsStored,
                    DefaultValueSql = operation.DefaultValueSql,
                    Comment = operation.Comment,
                    Collation = operation.Collation,
                    ClrType = operation.ClrType,
                    DefaultValue = operation.DefaultValue,
                    IsDestructiveChange = operation.IsDestructiveChange,
                    IsFixedLength = operation.IsFixedLength,
                    IsRowVersion = operation.IsRowVersion,
                    IsUnicode = operation.IsUnicode,
                    MaxLength = operation.MaxLength,
                    Precision = operation.Precision,
                    Scale = operation.Scale
                },
                model,
                builder);
        }

        if (operation.OldColumn.Name != operation.Name ||
            operation.OldColumn.Schema != operation.Schema ||
            operation.OldColumn.Table != operation.Table ||
            operation.OldColumn.ColumnType != operation.ColumnType ||
            operation.OldColumn.IsUnicode != operation.IsUnicode ||
            operation.OldColumn.IsFixedLength != operation.IsFixedLength ||
            operation.OldColumn.MaxLength != operation.MaxLength ||
            operation.OldColumn.Precision != operation.Precision ||
            operation.OldColumn.Scale != operation.Scale ||
            operation.OldColumn.IsRowVersion != operation.IsRowVersion ||
            operation.OldColumn.IsNullable != operation.IsNullable ||
            operation.OldColumn.DefaultValue != operation.DefaultValue ||
            operation.OldColumn.DefaultValueSql != operation.DefaultValueSql ||
            operation.OldColumn.ComputedColumnSql != operation.ComputedColumnSql ||
            operation.OldColumn.IsStored != operation.IsStored ||
            operation.OldColumn.Collation != operation.Collation)
        {
            // base.Generate(operation, model, builder);
        }

        if (operation.OldColumn.Comment != operation.Comment)
        {
            Comment(builder, "COLUMN", Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Table), operation.Comment);
        }
    }

    /// <inheritdoc />
    protected override void Generate(AddColumnOperation operation, IModel? model, MigrationCommandListBuilder builder, bool terminate = true)
    {
        DuckDBStructSchemaPlanner.ValidateStandaloneColumnOperation(operation, "add");

        ConfigureAutoIncrementColumn(operation.Table, operation.Schema, operation, model, builder);

        _renderingAddedColumn = true;
        try
        {
            base.Generate(operation, model, builder, terminate);
        }
        finally
        {
            _renderingAddedColumn = false;
        }

        if (operation.Comment != null)
        {
            Comment(builder, "COLUMN", Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Table), operation.Comment);
        }
    }

    /// <inheritdoc />
    protected override void DefaultValue(
        object? defaultValue,
        string? defaultValueSql,
        string? columnType,
        MigrationCommandListBuilder builder)
    {
        if (!_renderingAddedColumn
            || _capabilities.SupportsTypedAddColumnDefaults
            || defaultValueSql is not null
            || defaultValue is null or DBNull)
        {
            base.DefaultValue(defaultValue, defaultValueSql, columnType, builder);
            return;
        }

        var literal = DuckDBUntypedDefaultLiteral.Plan(defaultValue, table: null, column: null);
        builder
            .Append(" DEFAULT ")
            .Append(literal.IntegerValue is { } integer
                ? Dependencies.TypeMappingSource.GetMappingForValue(integer).GenerateSqlLiteral(integer)
                : Dependencies.TypeMappingSource.GetMapping(typeof(string)).GenerateSqlLiteral(literal.Text));
    }

    /// <inheritdoc />
    protected override void ComputedColumnDefinition(
        string? schema,
        string table,
        string name,
        ColumnOperation operation,
        IModel? model,
        MigrationCommandListBuilder builder)
    {
        builder
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(name))
            .Append(" ")
            .Append(RequireColumnType(operation))
            .Append(" GENERATED ALWAYS AS (")
            .Append(operation.ComputedColumnSql
                    ?? throw new InvalidOperationException($"Computed column SQL for column '{table}.{name}' is required."))
            .Append(")");

        if (operation.IsStored == true)
        {
            builder.Append(" STORED");
        }
    }

    /// <inheritdoc />
    protected override void Generate(RenameColumnOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        DuckDBStructSchemaPlanner.ValidateAnnotatedOperation(
            operation,
            operation.Name,
            operation.Table,
            "rename");
        builder.Append("ALTER TABLE ").AppendLine(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append("RENAME ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
            .Append(" TO ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.NewName))
            .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        EndStatement(builder);
    }

    /// <inheritdoc />
    protected override void Generate(
        DropColumnOperation operation,
        IModel? model,
        MigrationCommandListBuilder builder,
        bool terminate = true)
    {
        DuckDBStructSchemaPlanner.ValidateAnnotatedOperation(
            operation,
            operation.Name,
            operation.Table,
            "drop");
        base.Generate(operation, model, builder, terminate);
    }

    /// <summary>
    /// Appends a SQL command to add a comment on a specified database object.
    /// </summary>
    /// <param name="builder">The builder used to construct the list of migration commands.</param>
    /// <param name="objectType">The type of the object to comment on (e.g., "TABLE", "COLUMN").</param>
    /// <param name="objectName">The name of the object to comment on.</param>
    /// <param name="comment">The comment to be added to the object. Can be null.</param>
    protected virtual void Comment(
        MigrationCommandListBuilder builder,
        string objectType,
        string objectName,
        string? comment)
    {
        var stringTypeMapping = Dependencies.TypeMappingSource.FindMapping(typeof(string))!;

        builder.Append("COMMENT ON ").Append(objectType).Append(" ")
            .Append(objectName)
            .Append(" IS ")
            .AppendLine(stringTypeMapping.GenerateSqlLiteral(comment))
            .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);

        EndStatement(builder);
    }

    private static string RequireColumnType(ColumnOperation operation)
        => operation.ColumnType
           ?? throw new InvalidOperationException($"Column type for column '{operation.Table}.{operation.Name}' is required.");

    private void ConfigureAutoIncrementColumn(
        string table,
        string? schema,
        ColumnOperation column,
        IModel? model,
        MigrationCommandListBuilder builder)
    {
        if (column[DuckDBAnnotationNames.ValueGenerationStrategy] is not DuckDBValueGenerationStrategy.AutoIncrement)
        {
            return;
        }

        var sequenceName = $"{table}_{column.Name}_seq";

        Generate(new CreateSequenceOperation
        {
            Name = sequenceName,
            Schema = schema,
            ClrType = column.ClrType
        }, model, builder);

        if (string.IsNullOrEmpty(column.DefaultValueSql) && column.DefaultValue == null)
        {
            column.DefaultValueSql =
                $"nextval({DuckDBSequenceNameHelper.GenerateSequenceNameLiteral(sequenceName, schema)})";
        }
    }

    /// <inheritdoc />
    protected override void Generate(DropSequenceOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("DROP SEQUENCE IF EXISTS ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema))
            .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);

        EndStatement(builder);
    }

    protected override void Generate(RenameSequenceOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        if (operation.NewSchema != null && operation.Schema != operation.NewSchema)
        {
            builder.Append("ALTER SEQUENCE ").AppendLine(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema))
                .Append(" SET SCHEMA ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.NewSchema))
                .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
            EndStatement(builder, true);
        }

        if (operation.NewName != null && operation.Name != operation.NewName)
        {
            builder.Append("ALTER SEQUENCE ").AppendLine(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema))
                .Append(" RENAME TO ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.NewName, operation.NewSchema))
                .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
            EndStatement(builder, true);
        }
    }
}
