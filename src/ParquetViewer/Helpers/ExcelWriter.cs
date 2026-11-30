using ParquetViewer.Exceptions;
using System.IO;
using System.Text;

namespace ParquetViewer.Helpers;

/// <summary>
/// Produces a .xls file without using Excel
/// Source: https://www.codeproject.com/Articles/33850/Generate-Excel-files-without-using-Microsoft-Excel
/// </summary>
public class ExcelWriter
{
    private readonly BinaryWriter _writer;

    private readonly ushort[] _clBegin = [0x0809, 8, 0, 0x10, 0, 0];
    private readonly ushort[] _clEnd = [0x0A, 00];

    /// <summary>
    /// Cells hold 8-bit text, which Excel reads using the file's code page. Excel reads multi-byte text (UTF-8, Chinese
    /// code pages) with trailing NULs or garbage, so we use Windows-1252, which covers Western European text.
    /// Text with characters it doesn't have throws <see cref="XlsUnsupportedCharacterException"/> so the user can switch to .xlsx.
    /// </summary>
    private const ushort TEXT_CODE_PAGE = 1252;
    private static readonly Encoding _textEncoding = CreateTextEncoding();

    private static Encoding CreateTextEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); //.NET only has the Windows code pages once this is registered
        return Encoding.GetEncoding(TEXT_CODE_PAGE, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    //An RK number only has 30 bits for an integer, so anything outside this range has to be written as a double
    private const int MIN_RK_INTEGER = -(1 << 29);
    private const int MAX_RK_INTEGER = (1 << 29) - 1;

    private void WriteUshortArray(ushort[] value)
    {
        for (int i = 0; i < value.Length; i++)
            _writer.Write(value[i]);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ExcelWriter"/> class.
    /// </summary>
    /// <param name="stream">The stream.</param>
    public ExcelWriter(Stream stream)
    {
        _writer = new BinaryWriter(stream);
    }

    /// <summary>
    /// Writes the text cell value.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="col">The col.</param>
    /// <param name="value">The string value.</param>
    /// <exception cref="XlsUnsupportedCharacterException">The text has characters Windows-1252 doesn't have</exception>
    public void WriteCell(int row, int col, string value)
    {
        ushort[] clData = [0x0204, 0, 0, 0, 0, 0];
        byte[] plainText;
        try
        {
            plainText = _textEncoding.GetBytes(value);
        }
        catch (EncoderFallbackException ex)
        {
            throw new XlsUnsupportedCharacterException(ex);
        }
        int iLen = plainText.Length; //The lengths are in bytes
        clData[1] = (ushort)(8 + iLen);
        clData[2] = (ushort)row;
        clData[3] = (ushort)col;
        clData[5] = (ushort)iLen;
        WriteUshortArray(clData);
        _writer.Write(plainText);
    }

    /// <summary>
    /// Writes the integer cell value.
    /// </summary>
    /// <param name="row">The row number.</param>
    /// <param name="col">The column number.</param>
    /// <param name="value">The value.</param>
    public void WriteCell(int row, int col, int value)
    {
        if (value < MIN_RK_INTEGER || value > MAX_RK_INTEGER)
        {
            WriteCell(row, col, (double)value);
            return;
        }

        ushort[] clData = [0x027E, 10, 0, 0, 0];
        clData[2] = (ushort)row;
        clData[3] = (ushort)col;
        WriteUshortArray(clData);
        int iValue = value << 2 | 2;
        _writer.Write(iValue);
    }

    /// <summary>
    /// Writes the double cell value.
    /// </summary>
    /// <param name="row">The row number.</param>
    /// <param name="col">The column number.</param>
    /// <param name="value">The value.</param>
    public void WriteCell(int row, int col, double value)
    {
        ushort[] clData = [0x0203, 14, 0, 0, 0];
        clData[2] = (ushort)row;
        clData[3] = (ushort)col;
        WriteUshortArray(clData);
        _writer.Write(value);
    }

    /// <summary>
    /// Writes the empty cell.
    /// </summary>
    /// <param name="row">The row number.</param>
    /// <param name="col">The column number.</param>
    public void WriteCell(int row, int col)
    {
        ushort[] clData = [0x0201, 6, 0, 0, 0x17];
        clData[2] = (ushort)row;
        clData[3] = (ushort)col;
        WriteUshortArray(clData);
    }

    /// <summary>
    /// Must be called once for creating XLS file header
    /// </summary>
    public void BeginWrite()
    {
        WriteUshortArray(_clBegin);
        WriteUshortArray([0x0042, 2, TEXT_CODE_PAGE]); //CODEPAGE record, so the text reads the same on any system
    }

    /// <summary>
    /// Ends the writing operation, but does not close the stream
    /// </summary>
    public void EndWrite()
    {
        WriteUshortArray(_clEnd);
        _writer.Flush();
    }
}