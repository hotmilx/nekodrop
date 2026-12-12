// SPDX-License-Identifier: GPL-2.0-only
using System.Windows.Markup;

namespace NekoDrop;

/// <summary>{local:T key} in XAML.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string key) : MarkupExtension
{
    public TExtension() : this("") { }
    public string Key { get; set; } = key;
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Key);
}
