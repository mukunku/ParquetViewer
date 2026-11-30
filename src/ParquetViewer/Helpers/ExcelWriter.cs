using ParquetViewer.Exceptions;
using System;
using System.Globalization;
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
    /// Cells hold 8-bit text, which Excel reads using the file's code page. See <see cref="GetTextEncoding"/> for which one we use.
    /// Text with characters it doesn't have throws <see cref="XlsUnsupportedCharacterException"/> so the user can switch to .xlsx.
    /// </summary>
    private readonly Encoding _textEncoding;

    private const int DEFAULT_TEXT_CODE_PAGE = 1252; //Windows-1252, Western European

    static ExcelWriter()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); //.NET only has the Windows code pages once this is registered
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
        _textEncoding = GetTextEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage); //The user's regional format, not the UI language
    }

    /// <summary>
    /// The user's code page if it's a single-byte one, e.g. 1254 on Turkish or 1251 on Russian Windows, so their own language can be stored.
    /// Excel reads multi-byte text (UTF-8, Chinese, Japanese, Korean code pages) with trailing NULs or garbage, so those get Windows-1252.
    /// </summary>
    internal static Encoding GetTextEncoding(int userCodePage)
    {
        try
        {
            var encoding = GetStrictEncoding(userCodePage);
            if (encoding.IsSingleByte)
                return encoding;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            //Not a code page we can use, e.g. 0 for cultures that only use Unicode
        }

        return GetStrictEncoding(DEFAULT_TEXT_CODE_PAGE);

        static Encoding GetStrictEncoding(int codePage) =>
            Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    /// <summary>
    /// Writes the text cell value.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="col">The col.</param>
    /// <param name="value">The string value.</param>
    /// <exception cref="XlsUnsupportedCharacterException">The text has characters the file's code page doesn't have</exception>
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
        WriteUshortArray([0x0042, 2, (ushort)_textEncoding.CodePage]); //CODEPAGE record, so the text reads the same on any system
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