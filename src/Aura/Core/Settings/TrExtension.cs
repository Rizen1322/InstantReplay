using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;

namespace Aura.Core.Settings;

/// <summary>Двуязычный текст с обновлением через WPF binding, в том числе в шаблонах меню.</summary>
public sealed class TrExtension(string ru, string en) : MarkupExtension, IValueConverter
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        AsBinding().ProvideValue(serviceProvider);

    internal Binding AsBinding() => new(nameof(Loc.LanguageSource.IsEnglish))
        {
            Source = Loc.Source,
            Mode = BindingMode.OneWay,
            Converter = this
        };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? en : ru;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
