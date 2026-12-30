using System;
using System.Collections.Generic;

namespace Win11DesktopApp.Services
{
    /// <summary>How the salary report sorts names. The server has no language of Windows, so it brings its own class with this name.</summary>
    internal static class SalaryExportOrder
    {
        public static IComparer<string> Names => StringComparer.CurrentCultureIgnoreCase;
        /// <summary>The usual order of «Classic» in Excel.</summary>
        public static IComparer<string> Plain => Comparer<string>.Default;
    }
}
