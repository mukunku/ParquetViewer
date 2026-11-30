using MiniExcelLibs;
using ParquetViewer.Analytics;
using ParquetViewer.Engine;
using ParquetViewer.Engine.Exceptions;
using ParquetViewer.Exceptions;
using ParquetViewer.Helpers;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ParquetViewer;

public partial class MainForm
{
    public LoadingIcon ShowLoadingIcon(string message, long loadingBarMax = 0)
    {
        var loadingIcon = new LoadingIcon(this, message, loadingBarMax);
        loadingIcon.OnShow += (sender, e) =>
        {
            mainMenuStrip.Enabled = false;
            ToggleUserActionableControls(false);
            loadAllRowsButton.Enabled = false;
        };
        loadingIcon.OnHide += (sender, e) =>
        {
            mainMenuStrip.Enabled = true;
            ToggleUserActionableControls(true);
            loadAllRowsButton.Enabled = _mainDataSource?.Rows.Count < _openParquetEngine?.RecordCount;
        };

        loadingIcon.Show();
        return loadingIcon;

        //Disabling `mainTableLayoutPanel` also disables Labels which breaks
        //Dark Mode. So we disable individual user actionable controls instead.
        void ToggleUserActionableControls(bool enabled)
        {
            searchFilterLabel.Enabled = enabled;
            searchFilterTextBox.Enabled = enabled;
            runQueryButton.Enabled = enabled;
            clearFilterButton.Enabled = enabled;
            offsetTextBox.Enabled = enabled;
            recordCountTextBox.Enabled = enabled;
            mainGridView.Enabled = enabled;
        }
    }

    //TODO: Should we export floats and binary data with custom formatting if activated?
    //E.g. float -> Decimal format, Binary -> Size format, etc.
    //We can't use the gridview formattedValue directly as we're changing the type sometimes plus enumerating the dgv is really slow due to row unsharing.
    private async void ExportResults(FileType defaultFileType, string? filePathWithExtension = null)
    {
        string? filePath = null;
        LoadingIcon? loadingIcon = null;
        FileType? rerunType = null;
        filePathWithExtension = string.IsNullOrWhiteSpace(filePathWithExtension) ? null : filePathWithExtension;
        try
        {
            if (MainDataSource is null || MainDataSource.DefaultView.Count == 0)
                return;

            var rowCount = MainDataSource.DefaultView.Count;
            var columnCount = MainDataSource.Columns.Count;

            exportFileDialog.Title = Resources.Strings.RecordsToBeExportedTitleFormat.Format(rowCount);
            exportFileDialog.Filter = "CSV file (*.csv)|*.csv|JSON file (*.json)|*.json|Excel '93 file (*.xls)|*.xls|Excel '07 file (*.xlsx)|*.xlsx";
            exportFileDialog.FilterIndex = (int)defaultFileType + 1;

            if (_openParquetEngine?.Metadata.SchemaTree?.Children.All(s => s.IsPrimitive) == true
                && _openParquetEngine is Engine.ParquetNET.ParquetEngine)
            {
                exportFileDialog.Filter += "|Parquet file (*.parquet)|*.parquet";
            }

            if (filePathWithExtension is not null || exportFileDialog.ShowDialog() == DialogResult.OK)
            {
                filePath = filePathWithExtension ?? exportFileDialog.FileName;
                var fileExtension = Path.GetExtension(filePath);
                FileType? selectedFileType = UtilityMethods.ExtensionToFileType(fileExtension)
                    ?? throw new UnsupportedFileTypeException(fileExtension);

                CleanupFile(filePath); //Delete any existing file (user already confirmed any overwrite)

                var stopWatch = Stopwatch.StartNew();
                loadingIcon = ShowLoadingIcon(Resources.Strings.ExportingDataLabelText, (long)rowCount * columnCount);
                await ExportResultsImplAsync(MainDataSource, selectedFileType.Value, _openParquetEngine,
                    filePath, loadingIcon, _openFileOrFolderPath, loadingIcon.CancellationToken);

                if (loadingIcon.CancellationToken.IsCancellationRequested)
                {
                    CleanupFile(filePath);
                    MessageBox.Show(Resources.Strings.ExportCancelledMessage, Resources.Strings.ExportCancelledTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    long fileSizeInBytes = new FileInfo(filePath).Length;

                    FileExportEvent.FireAndForget(
                        selectedFileType.Value,
                        fileSizeInBytes,
                        rowCount,
                        columnCount,
                        stopWatch.ElapsedMilliseconds);

                    MessageBox.Show(this,
                        Resources.Strings.ExportSuccessfulMessageFormat.Format(Math.Round((fileSizeInBytes / 1024.0) / 1024.0, 2)),
                        Resources.Strings.ExportSuccessfulTitle,
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
        }
        catch (UnsupportedFileTypeException ex)
        {
            //Don't clean up since we didn't do anything yet
            ShowError(ex.Message, Resources.Errors.ExportFailedErrorTitle);
        }
        catch (IOException ex)
        {
            CleanupFile(filePath);
            ShowError(ex.Message, Resources.Errors.ExportFailedErrorTitle);
        }
        catch (XlsCellLengthException ex)
        {
            CleanupFile(filePath);
            rerunType = AskToSwitchToXlsx(
                Resources.Strings.SwitchFromXlsToXlsxMessageFormat.Format(ex.MaxLength, ex.FileType.GetExtension(), FileType.XLSX.GetExtension()),
                Resources.Strings.SwitchFromXlsToXlsxMessageTitle);
        }
        catch (XlsUnsupportedCharacterException ex)
        {
            CleanupFile(filePath);
            rerunType = AskToSwitchToXlsx(
                Resources.Strings.XlsUnsupportedCharactersMessageFormat.Format(ex.FileType.GetExtension(), FileType.XLSX.GetExtension()),
                Resources.Strings.XlsUnsupportedCharactersMessageTitle);
        }
        catch (UnauthorizedAccessException ex)
        {
            CleanupFile(filePath);
            HandleUnauthorizedAccessException(ex);
        }
        catch (Exception)
        {
            CleanupFile(filePath);
            throw;
        }
        finally
        {
            loadingIcon?.Dispose();
        }

        if (rerunType is not null)
        {
            ExportResults(default, filePath is not null ? Path.ChangeExtension(filePath, rerunType.Value.GetExtension()) : filePath);
        }

        FileType? AskToSwitchToXlsx(string message, string title)
        {
            //On re-run we will create the same file with the .xlsx extension.
            //If such a file already exists, we will overwrite it. I think this is fine
            //since the user was already okay with overwriting the .xls file.
            return MessageBox.Show(this, message, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Exclamation) == DialogResult.OK
                ? FileType.XLSX
                : null;
        }

        static void CleanupFile(string? filePath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(filePath))
                    File.Delete(filePath);
            }
            catch (Exception) { /*Swallow*/ }
        }
    }


    private static Task ExportResultsImplAsync(DataTable dataTable, FileType selectedFileType, IParquetEngine? engine,
        string filePath, IProgress<int> progress, string? sourceFileOrFolderPath, CancellationToken cancellationToken)
    {
        if (selectedFileType == FileType.CSV)
        {
            return WriteDataToCSVFileAsync(dataTable, filePath, cancellationToken, progress);
        }
        else if (selectedFileType == FileType.XLS)
        {
            const int MAX_XLS_COLUMN_COUNT = 256; //.xls format has a hard limit on 256 columns
            if (dataTable.Columns.Count > MAX_XLS_COLUMN_COUNT)
            {
                MessageBox.Show(
                    Resources.Errors.TooManyColumnsXlsErrorMessageFormat.Format(MAX_XLS_COLUMN_COUNT, dataTable.Columns.Count),
                    Resources.Errors.TooManyColumnsErrorTitle,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);

                return Task.CompletedTask;
            }

            return WriteDataToExcel93FileAsync(dataTable, filePath, cancellationToken, progress);
        }
        else if (selectedFileType == FileType.XLSX)
        {
            const int MAX_XLSX_COLUMN_COUNT = 16384; //.xlsx format has a hard limit on 16384 columns
            if (dataTable.Columns.Count > MAX_XLSX_COLUMN_COUNT)
            {
                MessageBox.Show(
                    Resources.Errors.TooManyColumnsXlsxErrorMessageFormat.Format(MAX_XLSX_COLUMN_COUNT, dataTable.Columns.Count),
                    Resources.Errors.TooManyColumnsErrorTitle,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);

                return Task.CompletedTask;
            }

            var sheetName = Path.GetFileNameWithoutExtension(sourceFileOrFolderPath) ?? "Sheet1";
            return WriteDataToExcel2007FileAsync(dataTable, filePath, sheetName, cancellationToken, progress);
        }
        else if (selectedFileType == FileType.JSON)
        {
            return WriteDataToJSONFileAsync(dataTable, filePath, cancellationToken, progress);
        }
        else if (selectedFileType == FileType.PARQUET)
        {
            ArgumentNullException.ThrowIfNull(engine);
            var engineTypeName = engine is Engine.ParquetNET.ParquetEngine ? "ParquetNET" : "DuckDB";
            return WriteDataToParquetFileAsync(engine, dataTable, filePath, progress, engineTypeName, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"Provided file type is not supported: '{selectedFileType}'"); //file extensions aren't private info so we don't wrap it in `backticks`
        }
    }

    internal static async Task WriteDataToExcel2007FileAsync(DataTable mainDataSource, string path, string sheetName, CancellationToken cancellationToken, IProgress<int> progress)
    {
        const int MAX_XLSX_SHEET_NAME_LENGTH = 31;

        //sanitize sheet name
        sheetName = Regex.Replace(sheetName, "[^a-zA-Z0-9 _\\-()]", string.Empty).Left(MAX_XLSX_SHEET_NAME_LENGTH);

        using var fs = new FileStream(path, FileMode.OpenOrCreate);

        var hasQueryFilter = !string.IsNullOrWhiteSpace(mainDataSource.DefaultView.RowFilter);
        var isSorted = !string.IsNullOrWhiteSpace(mainDataSource.DefaultView.Sort);
        if (hasQueryFilter || isSorted)
        {
            //We need to create a new DataTable from the filtered/sorted view. This unfortunately will cost us time and memory...
            using var cloneTable = await Task.Run(() => mainDataSource.DefaultView.ToTable());
            await fs.SaveAsAsync(cloneTable, printHeader: true, sheetName, ExcelType.XLSX, configuration: null, progress, cancellationToken);
        }
        else
        {
            await fs.SaveAsAsync(mainDataSource, printHeader: true, sheetName, ExcelType.XLSX, configuration: null, progress, cancellationToken);
        }
    }

    internal static Task WriteDataToCSVFileAsync(DataTable dataTable, string path, CancellationToken cancellationToken, IProgress<int> progress)
        => Task.Run(() =>
            {
                using var writer = new StreamWriter(path, false, Encoding.UTF8);

                var rowBuilder = new StringBuilder();
                bool isFirst = true;
                foreach (DataColumn column in dataTable.Columns)
                {
                    if (!isFirst)
                    {
                        rowBuilder.Append(',');
                    }
                    else
                    {
                        isFirst = false;
                    }

                    rowBuilder.Append(
                        column.ColumnName
                            .Replace("\r", string.Empty)
                            .Replace("\n", string.Empty)
                            .Replace(",", string.Empty));
                }
                writer.WriteLine(rowBuilder.ToString());

                string dateFormat = AppSettings.DateTimeDisplayFormat.GetDateFormat();
                string dateOnlyFormat = AppSettings.DateTimeDisplayFormat.GetDateOnlyFormat();
                string timeOnlyFormat = AppSettings.DateTimeDisplayFormat.GetTimeOnlyFormat();
                var columnCount = dataTable.Columns.Count;
                foreach (DataRowView row in dataTable.DefaultView)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    rowBuilder.Clear();
                    for (var i = 0; i < columnCount; i++)
                    {
                        if (i > 0)
                        {
                            rowBuilder.Append(',');
                        }

                        //Read just this value. row.Row.ItemArray would copy (and box) the entire row.
                        var value = row[i];
                        if (value is DateTime dt)
                        {
                            rowBuilder.Append(UtilityMethods.CleanCSVValue(dt.ToString(dateFormat)));
                        }
                        else if (value is DateOnly dateOnly)
                        {
                            rowBuilder.Append(UtilityMethods.CleanCSVValue(dateOnly.ToString(dateOnlyFormat)));
                        }
                        else if (value is TimeOnly timeOnly)
                        {
                            rowBuilder.Append(UtilityMethods.CleanCSVValue(timeOnly.ToString(timeOnlyFormat)));
                        }
                        else
                        {
                            var stringValue = value.ToString()!; //we never have `null` only `DBNull.Value`
                            rowBuilder.Append(UtilityMethods.CleanCSVValue(stringValue));
                        }
                    }

                    writer.WriteLine(rowBuilder.ToString());
                    progress.Report(columnCount);
                }
            }, cancellationToken);

    internal static Task WriteDataToExcel93FileAsync(DataTable dataTable, string path, CancellationToken cancellationToken, IProgress<int> progress)
        => Task.Run(() =>
            {
                string dateFormat = AppSettings.DateTimeDisplayFormat.GetDateFormat();
                string dateOnlyFormat = AppSettings.DateTimeDisplayFormat.GetDateOnlyFormat();
                string timeOnlyFormat = AppSettings.DateTimeDisplayFormat.GetTimeOnlyFormat();
                using var fs = new FileStream(path, FileMode.OpenOrCreate);
                var excelWriter = new ExcelWriter(fs);
                excelWriter.BeginWrite();

                //Write headers
                for (int i = 0; i < dataTable.Columns.Count; i++)
                {
                    excelWriter.WriteCell(0, i, dataTable.Columns[i].ColumnName);
                }

                //Write data
                for (int i = 0; i < dataTable.DefaultView.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    for (int j = 0; j < dataTable.Columns.Count; j++)
                    {
                        var value = dataTable.DefaultView[i][j];
                        if (value == DBNull.Value)
                        {
                            excelWriter.WriteCell(i + 1, j); //empty cell
                        }
                        else if (IsIntCastSafe(value))
                        {
                            excelWriter.WriteCell(i + 1, j, Convert.ToInt32(value));
                        }
                        else if (IsDoubleCastSafe(value))
                        {
                            excelWriter.WriteCell(i + 1, j, Convert.ToDouble(value));
                        }
                        else if (value is DateTime dt)
                        {
                            excelWriter.WriteCell(i + 1, j, dt.ToString(dateFormat));
                        }
                        else if (value is DateOnly dateOnly)
                        {
                            excelWriter.WriteCell(i + 1, j, dateOnly.ToString(dateOnlyFormat));
                        }
                        else if (value is TimeOnly timeOnly)
                        {
                            excelWriter.WriteCell(i + 1, j, timeOnly.ToString(timeOnlyFormat));
                        }
                        else
                        {
                            var stringValue = value.ToString();

                            //BUG: for some reason strings longer than 255 characters appear empty.
                            const int maxSupportedCellLength = 255;
                            if (stringValue!.Length > maxSupportedCellLength)
                            {
                                throw new XlsCellLengthException(maxSupportedCellLength);
                            }

                            excelWriter.WriteCell(i + 1, j, stringValue);
                        }
                    }
                    progress.Report(dataTable.Columns.Count);
                }

                bool IsIntCastSafe(object value) => value.GetType() == typeof(int)
                    || (value.GetType() == typeof(uint) && (uint)value < int.MaxValue)
                    || value.GetType() == typeof(sbyte)
                    || value.GetType() == typeof(byte);

                bool IsDoubleCastSafe(object value) => value.GetType() == typeof(double)
                    || value.GetType() == typeof(decimal)
                    || value.GetType() == typeof(float)
                    || value.GetType() == typeof(long)
                    || value.GetType() == typeof(uint);

                excelWriter.EndWrite();
            }, cancellationToken);

    internal static Task WriteDataToJSONFileAsync(DataTable dataTable, string path, CancellationToken cancellationToken, IProgress<int> progress)
        => Task.Run(() =>
            {
                using var fs = new FileStream(path, FileMode.OpenOrCreate);
                using var jsonWriter = new Engine.Utf8JsonWriterWithRunningLength(fs);

                var columnCount = dataTable.Columns.Count;
                jsonWriter.WriteStartArray();
                foreach (DataRowView row in dataTable.DefaultView)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    jsonWriter.WriteStartObject();
                    for (var i = 0; i < columnCount; i++)
                    {
                        var columnName = dataTable.Columns[i].ColumnName;
                        jsonWriter.WritePropertyName(columnName);

                        //Read just this value. Accessing row.Row.ItemArray would copy (and box) the entire row every time.
                        object value = row[i];
                        _ = Engine.Helpers.WriteValue(jsonWriter, value);
                    }
                    jsonWriter.WriteEndObject();
                    progress.Report(columnCount);
                }
                jsonWriter.WriteEndArray();
            }, cancellationToken);

    private static Task WriteDataToParquetFileAsync(IParquetEngine engine, DataTable dataTable, string path,
        IProgress<int> progress, string engineName, CancellationToken cancellationToken)
        => Task.Run(async () =>
            {
                var customMetadata = new Dictionary<string, string>
                        {
                            {
"ParquetViewer", @"
{
    ""CreatedWith"": ""ParquetViewer"",
    ""Version"": """ + Env.AssemblyVersion.ToString() + @""",
    ""Website"": ""https://github.com/mukunku/ParquetViewer"",
    ""CreationDate"": """ + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + @""",
    ""Engine"": """ + engineName + @"""
}"
                            }
                        };

                await engine.WriteDataToParquetFileAsync(dataTable, path, progress, customMetadata, cancellationToken);
            }, cancellationToken);

    private static void HandleAllFilesSkippedException(AllFilesSkippedException ex)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Resources.Errors.NoValidParquetFilesFoundErrorMessage);
        foreach (var skippedFile in ex.SkippedFiles)
        {
            sb.AppendLine($"-{skippedFile.FileName}");
        }
        ShowError(sb.ToString());
    }

    private static void HandleSomeFilesSkippedException(SomeFilesSkippedException ex)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Resources.Errors.SomeInvalidParquetFilesFoundErrorMessage);
        foreach (var skippedFile in ex.SkippedFiles)
        {
            sb.AppendLine($"-{skippedFile.FileName}");
        }
        ShowError(sb.ToString());
    }

    private static void HandleFileOpenException(FileOpenException ex)
    {
        ShowError(Resources.Errors.UnexpectedFileReadErrorMessageFormat.Format(ex));
    }

    private static void HandleFileNotFoundException(FileNotFoundException ex)
    {
        ShowError(ex.Message);
    }

    private static void HandleMultipleSchemasFoundException(MultipleSchemasFoundException ex)
    {
        var sb = new StringBuilder();
        sb.Append(Resources.Errors.MultipleSchemasDetectedErrorMessage);
        sb.AppendLine(" ");

        var schemaIndex = 1;
        const int topCount = 5;
        const int maxSchemasLimit = 10; //prevent a giant textbox from appearing
        foreach (var schema in ex.Schemas)
        {
            sb.AppendLine(Resources.Errors.MultipleSchemasDetectedEntriesErrorMessageFormat.Format(schemaIndex++));
            for (var i = 0; i < topCount; i++)
            {
                if (i == schema.Count)
                    break;

                sb.AppendLine($"  {schema.ElementAt(i)}");
            }

            if (schemaIndex > maxSchemasLimit)
            {
                sb.AppendLine("...");
                break;
            }
        }
        ShowError(sb.ToString());
    }

    private static void HandleMalformedFieldException(MalformedFieldException ex)
    {
        ShowError(Resources.Errors.MalformedFieldErrorMessageFormat.Format(ex.Message));
    }

    private static void HandleDecimalOverflowException(DecimalOverflowException ex)
        => ShowError(
               (ex.HasDetailedInfo ? Resources.Errors.DecimalValueTooLargeErrorMessageFormat
                    : Resources.Errors.DecimalValueUnknownSizeTooLargeErrorMessageFormat)
               .Format(
                   ex.FieldName,
                   ex.Precision,
                   ex.Scale,
                   DecimalOverflowException.MAX_DECIMAL_PRECISION,
                   DecimalOverflowException.MAX_DECIMAL_SCALE),
               Resources.Errors.DecimalValueTooLargeErrorTitle);

    private static void HandleOutOfMemoryException(OutOfMemoryException ex)
        => ShowError(ex.Message);

    private static void HandleUnauthorizedAccessException(UnauthorizedAccessException ex)
        => ShowError(ex.Message);

    private static void HandleTooManyRowsException(Exceptions.TooManyRowsException ex)
        => ShowError(ex.Message);

    private static void ShowError(string message, string? title = null)
        => MessageBox.Show(message, title ?? Resources.Errors.GenericErrorMessage, MessageBoxButtons.OK, MessageBoxIcon.Error);
}