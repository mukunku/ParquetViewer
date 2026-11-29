using ParquetViewer.Engine.Types;
using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace ParquetViewer.Tests;

/// <summary>
/// Covers <c>MainForm.WriteDataToExcel2007FileAsync</c>, the XLSX export. The file is read back as a zip of XML
/// instead of with MiniExcel, so a MiniExcel upgrade that writes a broken file can't be hidden by its own reader.
/// </summary>
[TestClass]
public class XlsxExportTests
{
    private static readonly XNamespace _spreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace _relationshipsNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace _packageRelationshipsNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";

    private readonly List<string> _tempFiles = [];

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
        table.Columns.Add("timestamp", typeof(DateTime));

        table.Rows.Add(1, "a", new ListValue([1, 2], typeof(int)), new DateTime(2024, 5, 17, 8, 30, 0));
        table.Rows.Add(2, DBNull.Value, DBNull.Value, DBNull.Value);
        table.Rows.Add(3, "say \"hi\", bye", new ListValue([], typeof(int)), new DateTime(2000, 1, 1));
        table.Rows.Add(4, "d", new ListValue([3], typeof(int)), DBNull.Value);
        return table;
    }

    private async Task<string> ExportAsync(DataTable table, string sheetName = "Sheet1")
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.xlsx");
        _tempFiles.Add(path);

        await MainForm.WriteDataToExcel2007FileAsync(table, path, sheetName, default, new Progress<int>());

        return path;
    }

    private static XDocument ReadXml(ZipArchive package, string entryName)
    {
        var entry = package.GetEntry(entryName);
        Assert.IsNotNull(entry, $"`{entryName}` is missing from the package");
        using var stream = entry.Open();
        return XDocument.Load(stream);
    }

    /// <summary>
    /// Reads the first sheet as rows of (cell type, cell text). Numbers, dates and booleans are in &lt;v&gt;,
    /// inline strings in &lt;is&gt;&lt;t&gt;, and shared strings are looked up by index.
    /// </summary>
    private static List<(string? Type, string Text)[]> ReadSheet(string path)
    {
        using var package = ZipFile.OpenRead(path);
        var sharedStrings = package.GetEntry("xl/sharedStrings.xml") is null
            ? []
            : ReadXml(package, "xl/sharedStrings.xml").Descendants(_spreadsheetNamespace + "si").Select(si => string.Concat(si.Descendants(_spreadsheetNamespace + "t").Select(t => t.Value))).ToList();

        return ReadXml(package, "xl/worksheets/sheet1.xml")
            .Descendants(_spreadsheetNamespace + "row")
            .Select(row => row.Elements(_spreadsheetNamespace + "c").Select(cell =>
            {
                var type = (string?)cell.Attribute("t");
                var text = type switch
                {
                    "inlineStr" => string.Concat(cell.Descendants(_spreadsheetNamespace + "t").Select(t => t.Value)),
                    "s" => sharedStrings[int.Parse(cell.Element(_spreadsheetNamespace + "v")!.Value, CultureInfo.InvariantCulture)],
                    _ => cell.Element(_spreadsheetNamespace + "v")?.Value ?? string.Empty
                };
                return (type, text);
            }).ToArray())
            .ToList();
    }

    private static string AsSpreadsheetNumber(DateTime value) => value.ToOADate().ToString("R", CultureInfo.InvariantCulture);

    [TestMethod]
    public async Task EXPORTS_EVERY_ROW_AND_VALUE()
    {
        var rows = ReadSheet(await ExportAsync(BuildTable()));

        Assert.HasCount(5, rows);
        CollectionAssert.AreEqual(new[] { "id", "name", "tags", "timestamp" }, rows[0].Select(cell => cell.Text).ToArray());

        //Numbers and dates are written as numbers (dates as days since 1900, which Excel formats as dates), so they can be calculated with
        CollectionAssert.AreEqual(new (string?, string)[] { ("n", "1"), ("inlineStr", "a"), ("inlineStr", "[1,2]"), ("n", AsSpreadsheetNumber(new DateTime(2024, 5, 17, 8, 30, 0))) }, rows[1]);

        //Nulls are empty cells
        Assert.AreEqual(("n", "2"), rows[2][0]);
        Assert.IsTrue(rows[2].Skip(1).All(cell => cell.Text == string.Empty), "Null values should be empty cells");

        CollectionAssert.AreEqual(new (string?, string)[] { ("n", "3"), ("inlineStr", "say \"hi\", bye"), ("inlineStr", "[]"), ("n", AsSpreadsheetNumber(new DateTime(2000, 1, 1))) }, rows[3]);
        Assert.AreEqual(("inlineStr", "[3]"), rows[4][2]);
        Assert.AreEqual(string.Empty, rows[4][3].Text);
    }

    [TestMethod]
    public async Task EXPORT_RESPECTS_DEFAULT_VIEW_SORT_AND_FILTER()
    {
        //A sorted or filtered view is copied to a new table before it's written, so this covers that path too
        var table = BuildTable();
        table.DefaultView.RowFilter = "id > 1";
        table.DefaultView.Sort = "id DESC";

        var rows = ReadSheet(await ExportAsync(table));

        var ids = rows.Skip(1 /*header*/).Select(row => row[0].Text).ToArray();
        CollectionAssert.AreEqual(new[] { "4", "3", "2" }, ids);
    }

    [TestMethod]
    [DataRow("report: 2024/Q1 (final)!", "report 2024Q1 (final)", DisplayName = "Characters Excel doesn't allow are removed")]
    [DataRow("a_very_long_file_name_that_goes_past_the_limit", "a_very_long_file_name_that_goes", DisplayName = "Names are cut to Excel's 31 character limit")]
    public async Task SHEET_NAME_IS_SANITIZED(string sheetName, string expectedSheetName)
    {
        var path = await ExportAsync(BuildTable(), sheetName);

        using var package = ZipFile.OpenRead(path);
        var sheet = ReadXml(package, "xl/workbook.xml").Descendants(_spreadsheetNamespace + "sheet").Single();
        Assert.AreEqual(expectedSheetName, (string?)sheet.Attribute("name"));
    }

    [TestMethod]
    public async Task EVERY_RELATIONSHIP_POINTS_TO_A_FILE_IN_THE_PACKAGE()
    {
        //Excel refuses to open a file (or offers to "repair" it) if a part references something that isn't there.
        //MiniExcel 2.0.0 renamed the sheet's drawing relationship, so this guards against an upgrade getting it half right.
        var path = await ExportAsync(BuildTable());

        using var package = ZipFile.OpenRead(path);
        var entryNames = package.Entries.Select(entry => entry.FullName).ToHashSet();
        int checkedTargets = 0, checkedIds = 0;
        foreach (var relsEntry in entryNames.Where(name => name.EndsWith(".rels")).ToList())
        {
            //"xl/worksheets/_rels/sheet1.xml.rels" describes "xl/worksheets/sheet1.xml" and its targets are relative to "xl/worksheets/"
            var sourceFolder = relsEntry[..relsEntry.IndexOf("_rels/", StringComparison.Ordinal)];
            var sourcePart = sourceFolder + Path.GetFileNameWithoutExtension(relsEntry);

            var relationships = ReadXml(package, relsEntry).Descendants(_packageRelationshipsNamespace + "Relationship")
                .Where(relationship => (string?)relationship.Attribute("TargetMode") != "External")
                .ToList();
            foreach (var relationship in relationships)
            {
                var target = (string)relationship.Attribute("Target")!;
                var resolvedTarget = new Uri(new Uri("pack://package/" + sourceFolder), target).AbsolutePath.TrimStart('/');
                Assert.Contains(resolvedTarget, entryNames, $"`{relsEntry}` points to `{target}`, which isn't in the package");
                checkedTargets++;
            }

            //Every relationship id the part uses must be one its .rels file declares
            if (entryNames.Contains(sourcePart) && sourcePart.EndsWith(".xml"))
            {
                var declaredIds = relationships.Select(relationship => (string)relationship.Attribute("Id")!).ToHashSet();
                var usedIds = ReadXml(package, sourcePart).Descendants().Attributes(_relationshipsNamespace + "id").Select(id => id.Value);
                foreach (var usedId in usedIds)
                {
                    Assert.Contains(usedId, declaredIds, $"`{sourcePart}` uses relationship `{usedId}`, which `{relsEntry}` doesn't declare");
                    checkedIds++;
                }
            }
        }

        //Make sure the checks above found something to check, e.g. if the namespaces changed they'd silently pass
        Assert.IsGreaterThan(0, checkedTargets);
        Assert.IsGreaterThan(0, checkedIds);
    }
}