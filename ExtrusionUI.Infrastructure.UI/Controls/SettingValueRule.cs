using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ExtrusionUI.Infrastructure.UI.Controls
{
    /// <summary>
    /// Binding validation for setting inputs: asks the bound <see cref="ViewModelBase.Validator"/> (if any) about the
    /// proposed text. A failed rule stops the binding from writing Value, so invalid input is never saved or sent; the
    /// input template shows Validation.Errors as a red border plus a short message.
    /// </summary>
    public sealed class SettingValueRule : ValidationRule
    {
        public SettingValueRule() : base(ValidationStep.RawProposedValue, false) { }

        public override ValidationResult Validate(object value, CultureInfo cultureInfo)
            => ValidationResult.ValidResult;

        public override ValidationResult Validate(object value, CultureInfo cultureInfo, BindingExpressionBase owner)
        {
            var item = (owner?.Target as FrameworkElement)?.DataContext as ViewModelBase;
            string error = item?.Validator?.Invoke(value as string ?? value?.ToString() ?? string.Empty);
            return error == null ? ValidationResult.ValidResult : new ValidationResult(false, error);
        }
    }
}
