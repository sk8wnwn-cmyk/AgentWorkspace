using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AgentWorkspace.Desktop.Converters;

public sealed class GroupAvatarMarkConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [Domain.ChatGroup group, Domain.WorkspaceState state]) return "";
        var peers = state.Groups.Where(g => !g.Archived && (group.AvatarPixels is { } pixels
            ? g.AvatarPixels == pixels : g.AvatarPixels is null && g.AvatarIndex == group.AvatarIndex)).ToList();
        if (peers.Count < 2) return "";
        string initial = StringInfo.GetNextTextElement(group.Name);
        if (peers.Count(g => StringInfo.GetNextTextElement(g.Name) == initial) == 1 && !int.TryParse(initial, out _)) return initial;
        return (peers.FindIndex(g => g.Id == group.Id) + 1).ToString(culture);
    }
    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BoolVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value is true;
        if (parameter?.ToString() == "inverse") visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is Visibility.Visible;
}
public sealed class EmptyVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value?.ToString()) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class RunStatusLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => ViewModels.Labels.Status(value is Domain.RunStatus status ? status : null);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
