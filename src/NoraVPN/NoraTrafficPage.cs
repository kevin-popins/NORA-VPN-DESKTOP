#if WINDOWS
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace Nvp;

internal sealed partial class NoraWpfWindow
{
    private readonly NoraTrafficHistory _sessions;
    private TextBlock? _trafficCaption;

    private UIElement TrafficPage()
    {
        var connected = _state == TunnelState.Connected;
        var content = new StackPanel { Margin = new Thickness(1, 0, 1, 8) };
        var header = new Grid();
        header.Children.Add(new TextBlock { Text = "Traffic", FontSize = 42, FontWeight = FontWeights.Bold });
        var statusColor = connected ? NoraWpfTheme.Green :
            _state == TunnelState.Failed ? NoraWpfTheme.Red : Color.FromRgb(157, 168, 186);
        var status = new StackPanel { Orientation = Orientation.Horizontal };
        status.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = NoraWpfTheme.Brush(statusColor), Margin = new Thickness(0, 1, 7, 0) });
        status.Children.Add(new TextBlock
        {
            Text = _state switch
            {
                TunnelState.Connected => "Connected",
                TunnelState.Connecting => "Connecting",
                TunnelState.Disconnecting => "Stopping",
                TunnelState.Failed => "Interrupted",
                _ => "Offline"
            },
            FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = NoraWpfTheme.Brush(statusColor)
        });
        header.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(18),
            Background = NoraWpfTheme.Brush(NoraWpfTheme.With(statusColor, 22)),
            BorderBrush = NoraWpfTheme.Brush(NoraWpfTheme.With(statusColor, 64)),
            BorderThickness = new Thickness(1), Child = status
        });
        content.Children.Add(header);
        _trafficCaption = new TextBlock
        {
            FontSize = 14, Foreground = NoraWpfTheme.MutedBrush, Margin = new Thickness(0, 6, 0, 20),
            TextWrapping = TextWrapping.Wrap, Text = TrafficCaption()
        };
        content.Children.Add(_trafficCaption);
        var graph = new NoraTrafficGraph { Height = 208, Active = connected, Margin = new Thickness(0, 3, 0, 0) };
        if (connected)
            graph.Seed(_trafficHistory, _trafficUpRate, _trafficDownRate, (long)_trafficUpBytes, (long)_trafficDownBytes, _connectedFor.Elapsed);
        _graphs.Add(graph);
        content.Children.Add(graph);

        var sessions = _sessions.Records;
        var heading = new Grid { Margin = new Thickness(0, 24, 0, 13) };
        heading.Children.Add(new TextBlock { Text = "Session history", FontSize = 22, FontWeight = FontWeights.Bold });
        heading.Children.Add(new TextBlock
        {
            Text = $"{sessions.Count} of 10", FontSize = 12, Foreground = NoraWpfTheme.MutedBrush,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        });
        content.Children.Add(heading);
        var rows = new StackPanel();
        if (sessions.Count == 0)
        {
            var empty = new DockPanel { Margin = new Thickness(18, 19, 18, 19) };
            empty.Children.Add(HistoryMark(false));
            var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            copy.Children.Add(new TextBlock { Text = "No completed sessions yet", FontSize = 15, FontWeight = FontWeights.SemiBold });
            copy.Children.Add(new TextBlock
            {
                Text = "After you disconnect, the duration and data usage will appear here.",
                Foreground = NoraWpfTheme.MutedBrush, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });
            empty.Children.Add(copy);
            rows.Children.Add(empty);
        }
        foreach (var session in sessions)
        {
            if (rows.Children.Count > 0)
                rows.Children.Add(new Border { Background = NoraWpfTheme.StrokeBrush, Height = 1, Margin = new Thickness(65, 0, 16, 0) });
            rows.Children.Add(TrafficHistoryRow(session));
        }
        content.Children.Add(new Border
        {
            Child = rows, Background = NoraWpfTheme.Brush(NoraWpfTheme.Card2),
            BorderBrush = NoraWpfTheme.StrokeBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(19)
        });
        return ScrollPage(content);
    }

    private string TrafficCaption() => _state switch
    {
        TunnelState.Connected when _trafficUpBytes + _trafficDownBytes > 0 => "Data sent and received during this VPN session.",
        TunnelState.Connected => "Waiting for the first packets.",
        TunnelState.Connecting => "Waiting for the VPN connection.",
        TunnelState.Disconnecting => "Finishing the current session.",
        _ => "Connect to see live speeds and data usage."
    };

    private static Border HistoryMark(bool active) => new()
    {
        Width = 36, Height = 36, CornerRadius = new CornerRadius(12),
        Margin = new Thickness(0, 0, 13, 0), VerticalAlignment = VerticalAlignment.Center,
        Background = NoraWpfTheme.Brush(active ? Color.FromArgb(25, 255, 156, 38) : Color.FromArgb(22, 160, 173, 194)),
        Child = new NoraIcon
        {
            Kind = NoraIconKind.History, Width = 21, Height = 21,
            Stroke = active ? NoraWpfTheme.OrangeBrush : NoraWpfTheme.MutedBrush
        }
    };

    private static Grid TrafficHistoryRow(NoraTrafficSession session)
    {
        var row = new Grid { Margin = new Thickness(16, 18, 16, 18) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(HistoryMark(true));
        var details = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        details.Children.Add(EmojiAwareTextBlock(NoraProtectedDisplay.Redact(session.ProfileName), new TextBlock
        {
            FontWeight = FontWeights.SemiBold, FontSize = 15, TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = NoraWpfTheme.TextBrush
        }));
        details.Children.Add(new TextBlock
        {
            Text = session.EndedAt.ToLocalTime().ToString("dd MMM, HH:mm", CultureInfo.CurrentCulture),
            Foreground = NoraWpfTheme.MutedBrush, FontSize = 12, Margin = new Thickness(0, 2, 0, 4)
        });
        var transfer = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold };
        transfer.Inlines.Add(new System.Windows.Documents.Run("↓ " + FormatBytes(session.DownlinkBytes))
            { Foreground = NoraWpfTheme.OrangeBrush });
        transfer.Inlines.Add(new System.Windows.Documents.Run("    ↑ " + FormatBytes(session.UplinkBytes))
            { Foreground = NoraWpfTheme.Brush(Color.FromRgb(150, 172, 235)) });
        details.Children.Add(transfer);
        Grid.SetColumn(details, 1);
        row.Children.Add(details);
        var stats = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var total = session.UplinkBytes > long.MaxValue - session.DownlinkBytes
            ? long.MaxValue : session.UplinkBytes + session.DownlinkBytes;
        stats.Children.Add(new TextBlock
        {
            Text = FormatBytes(total), HorizontalAlignment = HorizontalAlignment.Right,
            FontWeight = FontWeights.Bold, FontSize = 15, Foreground = NoraWpfTheme.TextBrush
        });
        var seconds = session.DurationSeconds;
        stats.Children.Add(new TextBlock
        {
            Text = $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}",
            FontFamily = NoraWpfTheme.MonoFont, FontSize = 11.5, Foreground = NoraWpfTheme.MutedBrush,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0)
        });
        Grid.SetColumn(stats, 2);
        row.Children.Add(stats);
        return row;
    }
}
#endif
