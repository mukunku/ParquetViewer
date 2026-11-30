using Parquet;
using ParquetViewer.Engine.Exceptions;
using ParquetViewer.Engine.Types;
using System.Data;

namespace ParquetViewer.Engine.ParquetNET;

public partial class ParquetEngine
{
    public async Task<Func<bool, DataTable>> ReadRowsAsync(List<string> selectedFields, int offset, int recordCount, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordCount, nameof(recordCount));
        ArgumentOutOfRangeException.ThrowIfNegative(offset, nameof(offset));

        long recordsLeftToRead = recordCount;
        var totalRowCountAfterOffset = Math.Max(0, RecordCount - offset);
        var result = BuildDataTableLite(selectedFields, (int)Math.Min(recordCount, totalRowCountAfterOffset));

        foreach (var reader in GetReaders(offset))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (recordsLeftToRead <= 0)
                break;

            recordsLeftToRead = await PopulateDataTableAsync(result, reader.ParquetReader, reader.RemainingOffset, recordsLeftToRead, cancellationToken, progress);
        }

        result.DataSetSize = RecordCount;

        return (logProgress) =>
        {
            var datatable = result.ToDataTableDispose(cancellationToken, logProgress ? progress : null);
            return datatable;
        };
    }

    private async Task<long> PopulateDataTableAsync(DataTableLite dataTable, ParquetReader parquetReader,
        long offset, long recordCount, CancellationToken cancellationToken, IProgress<int>? progress)
    {
        //Read column by column to generate each row in the datatable
        long totalRecordCountSoFar = 0;
        long rowsLeftToRead = recordCount;
        for (int i = 0; i < parquetReader.RowGroupCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var groupReader = parquetReader.OpenRowGroupReader(i);
            if (groupReader.RowCount > int.MaxValue)
                throw new ArgumentOutOfRangeException(
                    string.Format("Cannot handle row group sizes greater than {0}. Found {1} instead.", int.MaxValue, groupReader.RowCount));

            long rowsPassedUntilThisRowGroup = totalRecordCountSoFar;
            totalRecordCountSoFar += groupReader.RowCount;

            if (offset >= totalRecordCountSoFar)
                continue;

            if (rowsLeftToRead <= 0)
                break;

            long numberOfRecordsToReadFromThisRowGroup = Math.Min(Math.Min(totalRecordCountSoFar - offset, rowsLeftToRead), groupReader.RowCount);
            rowsLeftToRead -= numberOfRecordsToReadFromThisRowGroup;

            long recordsToSkipInThisRowGroup = Math.Max(offset - rowsPassedUntilThisRowGroup, 0);

            await ProcessRowGroupAsync(dataTable, groupReader, recordsToSkipInThisRowGroup, numberOfRecordsToReadFromThisRowGroup, cancellationToken, progress);
        }

        return rowsLeftToRead;
    }

    private async Task ProcessRowGroupAsync(DataTableLite dataTable, ParquetRowGroupReader groupReader,
        long skipRecords, long readRecords, CancellationToken cancellationToken, IProgress<int>? progress)
    {
        int rowBeginIndex = dataTable.Rows.Count;
        bool isFirstColumn = true;

        foreach (var columnLite in dataTable.Columns.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var field = (ParquetSchemaElement)columnLite.ParentSchema.GetChild(columnLite.Name);
            await ReadFieldAsync(dataTable, groupReader, rowBeginIndex, field, skipRecords,
                readRecords, isFirstColumn, cancellationToken, progress);

            isFirstColumn = false;
        }
    }

    /// <summary>
    /// Reads a field (primitive, or a list, map or struct nested to any depth) one row at a time.
    /// </summary>
    private static async Task ReadFieldAsync(DataTableLite dataTable, ParquetRowGroupReader groupReader, int rowBeginIndex, ParquetSchemaElement field,
        long skipRecords, long readRecords, bool isFirstColumn, CancellationToken cancellationToken, IProgress<int>? progress)
    {
        var fieldIndex = dataTable.Columns[field.Path]?.Ordinal ?? throw new ParquetEngineException($"Column `{field.Path}` is missing");
        var builder = await CreateValueBuilderAsync(field, groupReader, skipRecords, readRecords, cancellationToken);

        var rowIndex = rowBeginIndex;
        var progressUntilReport = 0;
        const int progressReportThreshold = 10;
        //The leaves already start at the first requested row, see ReadColumnAsync
        foreach (var value in builder.ReadRows(0, readRecords, cancellationToken))
        {
            if (isFirstColumn)
            {
                dataTable.NewRow();
            }

            dataTable.Rows[rowIndex]![fieldIndex] = value;
            rowIndex++;
            progressUntilReport++;

            //Report progress in bursts. Reporting every cell is measurably slower when loading tens of millions of cells
            if (progressUntilReport >= progressReportThreshold)
            {
                progress?.Report(progressUntilReport);
                progressUntilReport = 0;
            }
        }

        if (progressUntilReport > 0)
        {
            progress?.Report(progressUntilReport);
        }
    }

    /// <summary>
    /// Reads the leaf columns beneath <paramref name="field"/> and builds the matching tree of value builders.
    /// </summary>
    private static async Task<FieldValueBuilder> CreateValueBuilderAsync(ParquetSchemaElement field, ParquetRowGroupReader groupReader,
        long skipRecords, long readRecords, CancellationToken cancellationToken)
    {
        FieldValueBuilder builder;
        switch (field.FieldType)
        {
            case FieldTypeId.Primitive:
                var column = await ReadColumnAsync(groupReader, field, skipRecords, readRecords, cancellationToken);
                var leaf = new LeafCursor(column, column.RepetitionLevels, column.DefinitionLevels, field.Levels.MaxDefinitionLevel);
                builder = new PrimitiveValueBuilder(leaf, column.ValueType);
                break;
            case FieldTypeId.List:
                var repeatedField = field.GetListField();

                if (IsLegacyTwoLevelList(field))
                {
                    //The repeated node is the element itself, and its own repetition makes it the list.
                    //So we let this recursive call to CreateValueBuilderAsync create the list wrapper at the end.
                    builder = await CreateValueBuilderAsync(repeatedField, groupReader, skipRecords, readRecords, cancellationToken);
                }
                else
                {
                    //This is a regular three-tier list; we need to go one level deeper
                    var elementField = repeatedField.GetListItemField();
                    var element = await CreateValueBuilderAsync(elementField, groupReader, skipRecords, readRecords, cancellationToken);
                    builder = new ListValueBuilder(repeatedField.Levels.MaxDefinitionLevel, repeatedField.Levels.MaxRepetitionLevel, element);
                }
                break;
            case FieldTypeId.Map:
                var keyValueField = field.GetMapKeyValueField();
                var key = await CreateValueBuilderAsync(keyValueField.GetMapKeyField(), groupReader, skipRecords, readRecords, cancellationToken);
                if (field.IsKeyOnlyMap)
                {
                    //No values, so the repeated key_value node makes a list of the keys (like the repeated node of a LIST does)
                    builder = new ListValueBuilder(keyValueField.Levels.MaxDefinitionLevel, keyValueField.Levels.MaxRepetitionLevel, key);
                }
                else
                {
                    var value = await CreateValueBuilderAsync(keyValueField.GetMapValueField(), groupReader, skipRecords, readRecords, cancellationToken);
                    builder = new MapValueBuilder(keyValueField.Levels.MaxDefinitionLevel, keyValueField.Levels.MaxRepetitionLevel, key, value);
                }
                break;
            case FieldTypeId.Struct:
                var children = field.Children;
                var fields = new List<FieldValueBuilder>(children.Count);
                foreach (var child in children)
                {
                    fields.Add(await CreateValueBuilderAsync(child, groupReader, skipRecords, readRecords, cancellationToken));
                }
                builder = new StructValueBuilder(field.Levels.MaxDefinitionLevel, [.. children.Select(child => child.Path)], fields);
                break;
            default:
                throw new UnsupportedFieldException($"Field `{field.PathWithParent}` has an unknown type {field.FieldType}.");
        }

        //Only legacy layouts get here with a repeated field: a legacy two-tier list, where the repeated node is the element
        //and the list at the same time (there's no LIST wrapper). E.g.
        //  - a bare repeated primitive or struct field
        //  - the repeated node of a legacy two-level LIST (This is the IsLegacyTwoLevelList case above)
        //  - a repeated LIST or MAP group, i.e. a two-tier list whose elements are lists or maps
        //The repeated `list` and `key_value` nodes of standard three-level LISTs and MAPs never get here, those cases build them.
        var belongsToLegacyTwoLevelList = field.RepetitionType == RepetitionTypeId.Repeated;
        if (belongsToLegacyTwoLevelList)
        {
            return new ListValueBuilder(field.Levels.MaxDefinitionLevel, field.Levels.MaxRepetitionLevel, builder);
        }

        return builder;
    }

    /// <summary>
    /// Older writers left out the middle level of a LIST, making the repeated node the element itself. The Parquet spec's
    /// backward compatibility rules say that's the case when the repeated node:
    /// <list type="number">
    /// <item>isn't a group, e.g. <c>repeated int32 array</c></item>
    /// <item>is a group with more than one field</item>
    /// <item>is a group with one field that is itself repeated</item>
    /// <item>is a group with one field, named <c>array</c> or <c>&lt;list name&gt;_tuple</c></item>
    /// </list>
    /// Otherwise it's the standard three-level list, where the repeated node's only child is the element.
    /// </summary>
    /// <returns>False if <paramref name="listField"/> isn't a two level LIST</returns>
    private static bool IsLegacyTwoLevelList(ParquetSchemaElement listField)
    {
        if (listField.FieldType != FieldTypeId.List)
            return false;

        var repeatedField = listField.GetListField();
        return repeatedField.FieldType == FieldTypeId.Primitive
            || repeatedField.Children.Count > 1
            || (repeatedField.Children.Count == 1 && repeatedField.Children[0].RepetitionType == RepetitionTypeId.Repeated)
            || repeatedField.Path == "array"
            || repeatedField.Path == $"{listField.Path}_tuple";
    }

    private DataTableLite BuildDataTableLite(List<string> fields, int expectedRecordCount)
    {
        var parent = (ParquetSchemaElement)Metadata.SchemaTree;
        DataTableLite dataTable = new(expectedRecordCount);
        foreach (var field in fields)
        {
            var schema = parent.GetChild(field);

            var columnType = schema.ClrType;
            if (schema.RepetitionType == RepetitionTypeId.Repeated)
            {
                //Because we're going through top level fields, none of them should be REPEATED according to the Parquet spec.
                //But legacy writers do it so a field can be a list of itself. CreateValueBuilderAsync reads all of these as lists.
                switch (schema.FieldType)
                {
                    case FieldTypeId.List:
                        //A list of lists. Its ClrType is already ListValue
                        columnType = typeof(ListValue);
                        break;
                    case FieldTypeId.Map:
                        //A list of maps. Its ClrType is MapValue, but we read it as a list
                        columnType = typeof(ListValue);
                        break;
                    case FieldTypeId.Primitive:
                    case FieldTypeId.Struct:
                        //A legacy two tier list. Its ClrType is the element's type, but we read it as a list
                        columnType = typeof(ListValue);
                        break;
                    default:
                        break;
                }
            }

            dataTable.AddColumn(field, columnType, parent);
        }
        return dataTable;
    }

    private static async Task<ParquetColumnData> ReadColumnAsync(ParquetRowGroupReader groupReader, ParquetSchemaElement field,
        long skipRecords, long readRecords, CancellationToken cancellationToken)
    {
        try
        {
            //If we're reading the whole row group we should use the full read api as it is faster
            var isWholeRowGroup = skipRecords == 0 && readRecords >= groupReader.RowCount;
            return isWholeRowGroup
                ? await ReflectiveColumnReader.ReadAsync(groupReader, field, cancellationToken)
                : await ReflectiveColumnReader.ReadRangeAsync(groupReader, field, skipRecords, int.CreateSaturating(readRecords), cancellationToken);
        }
        catch (OverflowException ex)
        {
            var isDecimalField = field.SchemaElement?.ConvertedType == Parquet.Meta.ConvertedType.DECIMAL
                || field.SchemaElement?.LogicalType?.DECIMAL is not null;
            if (isDecimalField)
            {
                var scale = field.SchemaElement!.Scale ?? 0;
                var precision = field.SchemaElement.Precision ?? 0;
                if (scale > DecimalOverflowException.MAX_DECIMAL_SCALE
                    || precision > DecimalOverflowException.MAX_DECIMAL_PRECISION)
                {
                    throw new DecimalOverflowException(field.PathWithParent, precision, scale, ex);
                }
            }

            throw;
        }
        catch (ParquetException ex)
        {
            var maskedExMessage = ex.Message.Replace($"'{field.Path}'", $"`{field.Path}`");
            throw new ParquetEngineException(maskedExMessage, ex);
        }
    }
}