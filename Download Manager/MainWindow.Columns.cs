using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DownloadManager;

public partial class MainWindow
{
    private readonly Dictionary<(string Text, double FontSize, bool Bold), double> downloadTextWidths = new();
    private (DataGridColumn Column, Func<DownloadRow, string> Text, double CellInset, double FontSize)[] fittedDownloadColumns;
    private double downloadHeaderInset;
    private double downloadColumnDpi;
    private bool downloadColumnMinimumsDirty = true;
    private DataGridColumn sortedDownloadColumn;
    private ListSortDirection downloadSortDirection;

    private void SortDownloadFiles(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (e.Column.Header is not string header) return;
        bool descending = sortedDownloadColumn == e.Column
            ? downloadSortDirection == ListSortDirection.Ascending
            : settings.DownloadGridSortDescending.TryGetValue(header, out bool saved) && saved;
        SetDownloadSort(e.Column, descending);
        settings.DownloadGridSortColumn = header;
        settings.DownloadGridSortDescending[header] = descending;
        ApplyDownloadSort();
        SaveSettings();
    }

    private void SetDownloadSort(DataGridColumn column, bool descending)
    {
        if (sortedDownloadColumn != null) sortedDownloadColumn.SortDirection = null;
        sortedDownloadColumn = column;
        downloadSortDirection = descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        sortedDownloadColumn.SortDirection = downloadSortDirection;
    }

    private IEnumerable<DownloadRow> SortFileRows(IEnumerable<DownloadRow> files)
    {
        IEnumerable<DownloadRow> Order<TKey>(Func<DownloadRow, TKey> key, IComparer<TKey> comparer = null) =>
            downloadSortDirection == ListSortDirection.Ascending
                ? files.OrderBy(key, comparer) : files.OrderByDescending(key, comparer);

        if (sortedDownloadColumn == NameColumn) return Order(row => row.File.Name, StringComparer.CurrentCultureIgnoreCase);
        if (sortedDownloadColumn == SizeColumn) return Order(row => row.File.Size);
        if (sortedDownloadColumn == StatusColumn) return Order(row => row.Status, StringComparer.CurrentCulture);
        if (sortedDownloadColumn == EtaColumn) return Order(row => row.FileEtaSeconds);
        if (sortedDownloadColumn == DownloadedColumn) return Order(row => row.Received);
        if (sortedDownloadColumn == ProgressColumn) return Order(row => row.ShowProgress);
        return files;
    }

    private void ApplyDownloadSort()
    {
        if (sortedDownloadColumn == null) return;
        for (int header = 0; header < rows.Count;)
        {
            int first = header + 1;
            int end = first;
            while (end < rows.Count && !rows[end].IsPackage) end++;
            if (end - first > 1)
            {
                var sorted = SortFileRows(rows.Skip(first).Take(end - first)).ToArray();
                for (int i = 0; i < sorted.Length; i++)
                {
                    int target = first + i;
                    if (rows[target] != sorted[i]) rows.Move(rows.IndexOf(sorted[i]), target);
                }
            }
            header = end;
        }
    }

    private void InitializeDownloadColumns()
    {
        var widths = settings.DownloadGridColumnWidths ??= new Dictionary<string, double>();
        var sortDirections = settings.DownloadGridSortDescending ??= new Dictionary<string, bool>();
        foreach (var column in DownloadGrid.Columns)
        {
            if (column.Header is not string header) continue;
            if (column.CanUserSort && header == settings.DownloadGridSortColumn)
                SetDownloadSort(column, sortDirections.TryGetValue(header, out bool descending) && descending);
            if (!widths.TryGetValue(header, out double width) && column == NameColumn)
                width = settings.DownloadNameColumnWidth;
            if (width > 0 && !double.IsInfinity(width))
                column.Width = new DataGridLength(width);
        }
        if (sortedDownloadColumn == null) SetDownloadSort(NameColumn, false);

        var headerPadding = (Thickness)FindResource("GridHeaderPadding");
        var cellPadding = (Thickness)FindResource("GridCellPadding");
        var textMargin = new TextBlock { Style = DataGridTextColumn.DefaultElementStyle }.Margin;
        downloadHeaderInset = headerPadding.Left + headerPadding.Right;
        double cellInset = cellPadding.Left + cellPadding.Right;
        double textInset = cellInset + textMargin.Left + textMargin.Right;
        double fontSize = DownloadGrid.FontSize;
        fittedDownloadColumns = new (DataGridColumn, Func<DownloadRow, string>, double, double)[]
        {
            (AccountColumn, row => row.Account, cellInset + 14, fontSize),
            (SizeColumn, row => row.Size, textInset, fontSize),
            (StatusColumn, row => row.Status, textInset, fontSize),
            (SpeedColumn, row => row.Speed, textInset, fontSize),
            (ConnectionsColumn, row => row.Connections, textInset, fontSize),
            (EtaColumn, row => row.Eta, textInset, fontSize),
            (DownloadedColumn, row => row.Loaded, textInset, fontSize),
            (ProgressColumn, row => row.ShowProgress ? "100%" : "", cellInset, 11),
            (SaveToColumn, row => row.Destination, textInset, fontSize)
        };
        rows.CollectionChanged += (_, _) => downloadColumnMinimumsDirty = true;
    }

    private void RememberDownloadColumnWidths()
    {
        foreach (var column in DownloadGrid.Columns)
        {
            if (column.Header is not string header) continue;
            double width = column.Width.IsAbsolute ? column.Width.Value : column.ActualWidth;
            if (width > 0 && !double.IsInfinity(width))
                settings.DownloadGridColumnWidths[header] = width;
        }
    }

    private void FitAccountColumns()
    {
        double dpi = VisualTreeHelper.GetDpi(AccountGrid).PixelsPerDip;
        var typeface = new Typeface(AccountGrid.FontFamily, AccountGrid.FontStyle, AccountGrid.FontWeight, AccountGrid.FontStretch);
        var headerPadding = (Thickness)FindResource("GridHeaderPadding");
        var cellPadding = (Thickness)FindResource("GridCellPadding");
        var textMargin = new TextBlock { Style = DataGridTextColumn.DefaultElementStyle }.Margin;
        double cellInset = cellPadding.Left + cellPadding.Right + textMargin.Left + textMargin.Right;

        double Measure(string text) => MeasureGridText(AccountGrid, typeface, text ?? "", AccountGrid.FontSize, dpi);

        void Fit(DataGridColumn column, Func<SavedAccount, string> value = null)
        {
            double width = Measure((string)column.Header) + headerPadding.Left + headerPadding.Right;
            if (column.CanUserSort) width += 13;
            if (value != null)
                foreach (var account in settings.Accounts)
                    width = Math.Max(width, Measure(value(account)) + cellInset);
            width = Math.Ceiling(width * dpi) / dpi + 1;
            if (!column.Width.IsAbsolute || column.Width.Value != width) column.Width = new DataGridLength(width);
        }

        Fit(AccountEnabledColumn);
        Fit(AccountDomainColumn, account => account.Provider);
        Fit(AccountStatusColumn, account => account.DisplayStatus);
        Fit(AccountTrafficColumn, account => account.DownloadTraffic);
    }

    private static double MeasureGridText(DataGrid grid, Typeface typeface, string text, double fontSize, double dpi) =>
        new FormattedText(text, CultureInfo.CurrentCulture, grid.FlowDirection, typeface, fontSize, Brushes.Black, dpi)
            .WidthIncludingTrailingWhitespace;

    private void UpdateDownloadColumnMinimums()
    {
        double dpi = VisualTreeHelper.GetDpi(DownloadGrid).PixelsPerDip;
        if (dpi != downloadColumnDpi)
        {
            downloadColumnDpi = dpi;
            downloadTextWidths.Clear();
            downloadColumnMinimumsDirty = true;
        }
        if (!downloadColumnMinimumsDirty) return;

        var typeface = new Typeface(DownloadGrid.FontFamily, DownloadGrid.FontStyle, DownloadGrid.FontWeight, DownloadGrid.FontStretch);
        var boldTypeface = new Typeface(DownloadGrid.FontFamily, DownloadGrid.FontStyle, FontWeights.Bold, DownloadGrid.FontStretch);
        double Measure(string text, double fontSize, bool bold = false)
        {
            var key = (text, fontSize, bold);
            if (downloadTextWidths.TryGetValue(key, out double width)) return width;
            width = MeasureGridText(DownloadGrid, bold ? boldTypeface : typeface, text, fontSize, dpi);
            if (downloadTextWidths.Count >= 4096) downloadTextWidths.Clear();
            downloadTextWidths[key] = width;
            return width;
        }

        foreach (var (column, text, inset, fontSize) in fittedDownloadColumns)
        {
            double required = Measure((string)column.Header, DownloadGrid.FontSize) + downloadHeaderInset;
            if (column.CanUserSort) required += 13;
            foreach (var row in rows)
                required = Math.Max(required, Measure(text(row), fontSize, row.IsPackage) + inset);
            required = Math.Ceiling(required * dpi) / dpi;

            if (column.MinWidth != required) column.MinWidth = required;
            if (column.Width.IsAbsolute && column.Width.Value < required)
                column.Width = new DataGridLength(required);
        }
        downloadColumnMinimumsDirty = false;
    }
}
