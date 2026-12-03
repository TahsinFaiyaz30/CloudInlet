using CloudInlet.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet.Views;

public sealed class ActivityTemplateSelector : DataTemplateSelector
{
    public DataTemplate FileTemplate { get; set; } = null!;
    public DataTemplate JobTemplate { get; set; } = null!;

    protected override DataTemplate SelectTemplateCore(object item) => item switch
    {
        CloudJobItem => JobTemplate,
        _ => FileTemplate
    };
    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
