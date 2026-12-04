using System;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using VariLab.ViewModels;

namespace VariLab;

/// <summary>
/// Given a view model, returns the corresponding view (VM→View by name). VariLab mostly wires its
/// tab views explicitly in MainWindow.axaml, so this is the ecosystem-standard fallback for any VM
/// placed as content without an explicit template. Tab views live under VariLab.Views.Tabs, so this
/// tries both the plain VariLab.Views.<X>View and VariLab.Views.Tabs.<X>View.
/// </summary>
[RequiresUnreferencedCode(
    "Default implementation of ViewLocator involves reflection which may be trimmed away.",
    Url = "https://docs.avaloniaui.net/docs/concepts/view-locator")]
public class ViewLocator : IDataTemplate
{
    public Control? Build(object? param)
    {
        if (param is null)
            return null;

        var baseName = param.GetType().FullName!.Replace("ViewModel", "View", StringComparison.Ordinal);
        var type = Type.GetType(baseName)
                   ?? Type.GetType(baseName.Replace("VariLab.Views.", "VariLab.Views.Tabs.", StringComparison.Ordinal));

        if (type != null)
            return (Control)Activator.CreateInstance(type)!;

        return new TextBlock { Text = "Not Found: " + baseName };
    }

    public bool Match(object? data) => data is ViewModelBase;
}
