using ParquetViewer.Engine.Types;
using ParquetViewer.Exceptions;
using ParquetViewer.Helpers;
using ParquetViewer.Tests.TestHelpers;
using System.Data;
using System.Globalization;
using System.Text;

namespace ParquetViewer.Tests;

/// <summary>
/// Covers <c>MainForm.WriteDataToExcel93FileAsync</c>, the XLS export. The file is read back record by record
/// (see <see cref="ExcelWriter"/> for the 5 record types it writes), so a record with a wrong length fails the read.
/// </summary>
[TestClass]
public class XlsExportTests
{
    private const ushort BOF = 0x0809, EOF = 0x000A, CODEPAGE = 0x0042, BLANK = 0x0201, NUMBER = 0x0203, LABEL = 0x0204, RK = 0x027E;

    static XlsExportTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly List<string> _tempFiles = [];

    /// <summary>
    /// The code page of the last exported file
    /// </summary>
    private int _codePage;

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var file in _tempFiles)
        {
            try { File.Delete(file); } catch { /*Swallow*/ }
        }
    }

    private static DataTable BuildTable()
    {
        var table = new DataTable();
        table.Columns.Add("id", typeof(int));
        table.Columns.Add("name", typeof(string));
        table.Columns.Add("tags", typeof(ListValue));
        table.Columns.Add("price", typeof(decimal));
        table.Columns.Add("count", typeof(long));
        table.Columns.Add("ratio", typeof(double));
        table.Columns.Add("timestamp", typeof(DateTime));
        table.Columns.Add("day", typeof(DateOnly));
        table.Columns.Add("time", typeof(TimeOnly));

        table.Rows.Add(1, "a", new ListValue([1, 2], typeof(int)), 12.345m, 5_000_000_000L, 0.1,
            new DateTime(2024, 5, 17, 8, 30, 0), new DateOnly(2024, 5, 17), new TimeOnly(8, 30, 15));
        table.Rows.Add(2, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
        table.Rows.Add(3, "say \"hi\", bye", new ListValue([], typeof(int)), -1m, 0L, -2.5,
            new DateTime(2000, 1, 1), new DateOnly(2000, 1, 1), new TimeOnly(0, 0));
        return table;
    }

    /// <param name="culture">The user's regional format to export with, which decides the file's code page. Leaves the current one when null.</param>
    private async Task<List<Cell>> ExportAsync(DataTable table, IProgress<int>? progress = null, CancellationToken cancellationToken = default,
        string? culture = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.xls");
        _tempFiles.Add(path);

        //Only changes the culture for the rest of this method (and the export's Task.Run), not for the caller
        if (culture is not null)
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

        await MainForm.WriteDataToExcel93FileAsync(table, path, cancellationToken, progress ?? new Progress<int>());

        return ReadCells(await File.ReadAllBytesAsync(path));
    }

    private sealed record Cell(int Row, int Column, ushort Type, object? Value);

    /// <summary>
    /// Reads every record and checks the file starts with BOF, ends with EOF, and the record lengths add up to the file size.
    /// Text is decoded with the file's code page, which is saved in <see cref="_codePage"/>.
    /// </summary>
    private List<Cell> ReadCells(byte[] file)
    {
        var cells = new List<Cell>();
        var records = new List<ushort>();
        Encoding? textEncoding = null;
        var position = 0;
        while (position < file.Length)
        {
            Assert.IsLessThanOrEqualTo(file.Length, position + 4, $"Record header at byte {position} runs past the end of the file");
            var type = BitConverter.ToUInt16(file, position);
            var length = BitConverter.ToUInt16(file, position + 2);
            Assert.IsLessThanOrEqualTo(file.Length, position + 4 + length, $"Record 0x{type:X4} at byte {position} runs past the end of the file");
            var body = file.AsSpan(position + 4, length);
            records.Add(type);

            if (type is BLANK or NUMBER or LABEL or RK)
            {
                int row = BitConverter.ToUInt16(body[0..2]), column = BitConverter.ToUInt16(body[2..4]);
                object? value = type switch
                {
                    NUMBER => BitConverter.ToDouble(body[6..14]),
                    RK => BitConverter.ToInt32(body[6..10]) >> 2, //An RK integer is stored shifted left by 2 with flag bits in the bottom 2
                    LABEL => (textEncoding ?? throw new AssertFailedException("Text came before the CODEPAGE record")).GetString(body[8..]),
                    _ => null
                };
                if (type is LABEL)
                    Assert.AreEqual(length - 8, BitConverter.ToUInt16(body[6..8]), "LABEL record's text length doesn't match its record length");

                cells.Add(new Cell(row, column, type, value));
            }
            else if (type is CODEPAGE)
            {
                _codePage = BitConverter.ToUInt16(body);
                textEncoding = Encoding.GetEncoding(_codePage);
                Assert.IsTrue(textEncoding.IsSingleByte, $"Code page {_codePage} isn't single-byte, so Excel won't read its text right");
            }
            else
            {
                Assert.IsTrue(type is BOF or EOF, $"Unexpected record 0x{type:X4} at byte {position}");
            }

            position += 4 + length;
        }

        Assert.AreEqual(BOF, records[0], "The file should start with a BOF record");
        Assert.AreEqual(CODEPAGE, records[1], "The code page should come right after BOF so it applies to all text");
        Assert.AreEqual(EOF, records[^1], "The file should end with an EOF record");
        return cells;
    }

    private static Cell[] Row(List<Cell> cells, int row) => [.. cells.Where(cell => cell.Row == row).OrderBy(cell => cell.Column)];

    [TestMethod]
    public async Task EXPORTS_EVERY_ROW_AND_VALUE()
    {
        var cells = await ExportAsync(BuildTable());

        Assert.AreEqual(4 * 9, cells.Count, "Expected a cell for every header and value");
        CollectionAssert.AreEqual(new object[] { "id", "name", "tags", "price", "count", "ratio", "timestamp", "day", "time" },
            Row(cells, 0).Select(cell => cell.Value).ToArray());
        Assert.IsTrue(Row(cells, 0).All(cell => cell.Type == LABEL), "Headers should be text");

        //Small integers are RK numbers, other numbers are doubles, dates are written as text in the user's display format
        var dateFormat = AppSettings.DateTimeDisplayFormat.GetDateFormat();
        var dateOnlyFormat = AppSettings.DateTimeDisplayFormat.GetDateOnlyFormat();
        var timeOnlyFormat = AppSettings.DateTimeDisplayFormat.GetTimeOnlyFormat();
        CollectionAssert.AreEqual(new Cell[]
        {
            new(1, 0, RK, 1),
            new(1, 1, LABEL, "a"),
            new(1, 2, LABEL, "[1,2]"),
            new(1, 3, NUMBER, 12.345),
            new(1, 4, NUMBER, 5_000_000_000d),
            new(1, 5, NUMBER, 0.1),
            new(1, 6, LABEL, new DateTime(2024, 5, 17, 8, 30, 0).ToString(dateFormat)),
            new(1, 7, LABEL, new DateOnly(2024, 5, 17).ToString(dateOnlyFormat)),
            new(1, 8, LABEL, new TimeOnly(8, 30, 15).ToString(timeOnlyFormat)),
        }, Row(cells, 1));

        //Nulls are blank cells
        Assert.AreEqual(new Cell(2, 0, RK, 2), Row(cells, 2)[0]);
        Assert.IsTrue(Row(cells, 2).Skip(1).All(cell => cell.Type == BLANK), "Null values should be blank cells");

        CollectionAssert.AreEqual(new object[] { 3, "say \"hi\", bye", "[]", -1d, 0d, -2.5 },
            Row(cells, 3).Take(6).Select(cell => cell.Value).ToArray());
    }

    [TestMethod]
    public async Task EXPORT_RESPECTS_DEFAULT_VIEW_SORT_AND_FILTER()
    {
        var table = BuildTable();
        table.DefaultView.RowFilter = "id > 1";
        table.DefaultView.Sort = "id DESC";

        var cells = await ExportAsync(table);

        var ids = cells.Where(cell => cell.Row > 0 && cell.Column == 0).OrderBy(cell => cell.Row).Select(cell => cell.Value).ToArray();
        CollectionAssert.AreEqual(new object[] { 3, 2 }, ids);
    }

    [TestMethod]
    public async Task PROGRESS_IS_REPORTED_ONCE_PER_ROW()
    {
        var progress = new ProgressRecorder();

        await ExportAsync(BuildTable(), progress);

        //One report per row, each covering all 9 columns, so the loading bar still reaches 100%
        CollectionAssert.AreEqual(new[] { 9, 9, 9 }, progress.Reports);
    }

    [TestMethod]
    public async Task CANCELLING_STOPS_AT_THE_NEXT_ROW()
    {
        using var cancellation = new CancellationTokenSource();
        var progress = new ProgressRecorder(onReport: cancellation.Cancel); //Cancel as soon as the first row is written

        //Still a valid file (ReadCells checks it ends with EOF), with only the header and first row in it
        var cells = await ExportAsync(BuildTable(), progress, cancellation.Token);

        CollectionAssert.AreEqual(new[] { 0, 1 }, cells.Select(cell => cell.Row).Distinct().ToArray());
    }

    [TestMethod]
    [DataRow(1252, 1252, DisplayName = "Western European")]
    [DataRow(1254, 1254, DisplayName = "Turkish")]
    [DataRow(1250, 1250, DisplayName = "Central European")]
    [DataRow(1251, 1251, DisplayName = "Cyrillic")]
    [DataRow(936, 1252, DisplayName = "Simplified Chinese is multi-byte")]
    [DataRow(950, 1252, DisplayName = "Traditional Chinese is multi-byte")]
    [DataRow(932, 1252, DisplayName = "Japanese is multi-byte")]
    [DataRow(949, 1252, DisplayName = "Korean is multi-byte")]
    [DataRow(0, 1252, DisplayName = "Unicode only cultures have no code page")]
    public void THE_USERS_CODE_PAGE_IS_USED_IF_IT_IS_SINGLE_BYTE(int userCodePage, int expectedCodePage)
    {
        Assert.AreEqual(expectedCodePage, ExcelWriter.GetTextEncoding(userCodePage).CodePage);
    }

    /// <summary>
    /// Text used to be written as UTF-8 with its length in characters, so any accented character made every record after it unreadable.
    /// Now it's written in the user's code page, so text in their own language can be stored.
    /// </summary>
    [TestMethod]
    [DataRow("en-US", 1252, "naïve café “quoted” €5", DisplayName = "Western European")]
    [DataRow("tr-TR", 1254, "Şişli’de güzel bir gün, İyi Iğdır ılık", DisplayName = "Turkish")]
    [DataRow("pl-PL", 1250, "Łódź, zażółć gęślą jaźń", DisplayName = "Polish")]
    [DataRow("ru-RU", 1251, "Съешь же ещё этих мягких булок", DisplayName = "Russian")]
    [DataRow("el-GR", 1253, "Καλημέρα κόσμε", DisplayName = "Greek")]
    public async Task TEXT_IS_WRITTEN_IN_THE_USERS_CODE_PAGE(string culture, int expectedCodePage, string text)
    {
        var table = new DataTable();
        table.Columns.Add(text, typeof(string));
        table.Columns.Add("after", typeof(int));
        table.Rows.Add(text, 1);

        var cells = await ExportAsync(table, culture: culture);

        Assert.AreEqual(expectedCodePage, _codePage);
        CollectionAssert.AreEqual(new object[] { text, "after" }, Row(cells, 0).Select(cell => cell.Value).ToArray());
        CollectionAssert.AreEqual(new object[] { text, 1 }, Row(cells, 1).Select(cell => cell.Value).ToArray());
    }

    /// <summary>
    /// An .xls cell can only hold text in a single-byte code page, so the export stops and the user is asked to switch to .xlsx
    /// instead of the characters being lost.
    /// </summary>
    [TestMethod]
    [DataRow("en-US", "中文测试", DisplayName = "Chinese")]
    [DataRow("zh-CN", "中文测试", DisplayName = "Chinese on a Chinese system")]
    [DataRow("ja-JP", "日本語", DisplayName = "Japanese on a Japanese system")]
    [DataRow("en-US", "emoji 😀", DisplayName = "Emoji")]
    [DataRow("en-US", "Şişli", DisplayName = "Turkish on a Western system")]
    public async Task TEXT_THE_CODE_PAGE_DOES_NOT_HAVE_IS_REJECTED(string culture, string text)
    {
        var table = new DataTable();
        table.Columns.Add("text", typeof(string));
        table.Rows.Add("fine");
        table.Rows.Add(text);
        await Assert.ThrowsAsync<XlsUnsupportedCharacterException>(() => ExportAsync(table, culture: culture));

        //Same for column names
        var header = new DataTable();
        header.Columns.Add(text, typeof(int));
        header.Rows.Add(1);
        await Assert.ThrowsAsync<XlsUnsupportedCharacterException>(() => ExportAsync(header, culture: culture));
    }

    /// <summary>
    /// RK numbers only have 30 bits for an integer, so bigger ones used to overflow and come out as a different number.
    /// </summary>
    [TestMethod]
    public async Task LARGE_INTEGERS_KEEP_THEIR_VALUE()
    {
        var table = new DataTable();
        table.Columns.Add("value", typeof(int));
        foreach (var value in new[] { 536_870_911, 536_870_912, -536_870_912, -536_870_913, 1_000_000_000, int.MaxValue, int.MinValue })
            table.Rows.Add(value);
        table.Columns.Add("unsigned", typeof(uint));
        table.Rows[0]["unsigned"] = 1_000_000_000u; //Written through the same int path

        var cells = await ExportAsync(table);

        CollectionAssert.AreEqual(new Cell[]
        {
            new(1, 0, RK, 536_870_911), //The biggest and smallest integers an RK number can hold
            new(2, 0, NUMBER, 536_870_912d),
            new(3, 0, RK, -536_870_912),
            new(4, 0, NUMBER, -536_870_913d),
            new(5, 0, NUMBER, 1_000_000_000d),
            new(6, 0, NUMBER, (double)int.MaxValue),
            new(7, 0, NUMBER, (double)int.MinValue),
        }, cells.Where(cell => cell.Row > 0 && cell.Column == 0).ToArray());
        Assert.AreEqual(new Cell(1, 1, NUMBER, 1_000_000_000d), Row(cells, 1)[1]);
    }

    [TestMethod]
    public async Task TEXT_OVER_255_CHARACTERS_IS_REJECTED()
    {
        var table = new DataTable();
        table.Columns.Add("text", typeof(string));
        table.Rows.Add(new string('a', 255));

        var cells = await ExportAsync(table);
        Assert.AreEqual(new string('a', 255), Row(cells, 1).Single().Value, "255 characters is the most a cell can hold");

        table.Rows.Add(new string('b', 256));
        var ex = await Assert.ThrowsAsync<XlsCellLengthException>(() => ExportAsync(table));
        Assert.AreEqual(255, ex.MaxLength);
    }
}