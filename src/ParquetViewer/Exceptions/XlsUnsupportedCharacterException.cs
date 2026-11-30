using ParquetViewer.Helpers;
using System;

namespace ParquetViewer.Exceptions;

/// <summary>
/// Thrown when text has characters an .xls file can't store, see <see cref="ExcelWriter"/>.
/// </summary>
public class XlsUnsupportedCharacterException : Exception
{
    public readonly FileType FileType = FileType.XLS;

    public XlsUnsupportedCharacterException(Exception? innerException = null)
       : base("Text has characters that can't be stored in an .xls file", innerException)
    {
    }
}
