
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ExtrusionUI.VirtualKeyboard.Control;
using Prism.Commands;

namespace ExtrusionUI.VirtualKeyboard
{
    /// <summary>
    /// Touch numeric keypad (a Popup, so it is its own top-level window above the WinForms-hosted charts).
    /// Keys edit a private buffer; OK validates it (Validator from NumericKeyboardBase) and hands it to
    /// <see cref="NumericKeyboardBase"/> which writes it into the target TextBox and commits through the TextBox's
    /// normal Enter path. Cancel/Esc closes without changing anything. Physical keys are routed here by
    /// NumericKeyboardBase while the keypad is open.
    /// </summary>
    public partial class NumericKeyboard : Popup
    {
        #region Private data

        // Kept for compatibility with existing bindings/callers.
        public DelegateCommand<object> numericButtonClick { get; set; }
        public DelegateCommand<object> closeClick { get; set; }
        public DelegateCommand<object> enterClick { get; set; }

        private static readonly Brush DisplayNormalBg = Frozen(0xF5, 0xF5, 0xF5), DisplayNormalBorder = Frozen(0xE0, 0xE0, 0xE0);
        private static readonly Brush DisplayErrorBg = Frozen(0xFF, 0xF5, 0xF5), DisplayErrorBorder = Frozen(0xD3, 0x2F, 0x2F);
        private static readonly Brush TextNormal = Frozen(0x21, 0x21, 0x21), TextPlaceholder = Frozen(0x9E, 0x9E, 0x9E);
        private static readonly Brush HintBrush = Frozen(0x75, 0x75, 0x75), ErrorBrush = Frozen(0xC6, 0x28, 0x28);
        private const int MaxLength = 12;
        private const int AddressMaxLength = 64;

        /// <summary>Address entry for the current target (see <see cref="NumericKeyboardBase.IsAddressProperty"/>).</summary>
        public bool IsAddress { get; private set; }

        private FrameworkElement _target;
        private string _current = string.Empty;
        private string _buffer = string.Empty;
        private bool _touched;
        private bool _showError;
        private bool _allowNegative;
        private Func<string, string> _validator;
        private Func<string> _hint;
        private readonly string _decimal = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;

        #endregion Private data

        #region Constructor

        public NumericKeyboard()
        {
            InitializeComponent();

            numericButtonClick = new DelegateCommand<object>(o => { Button b = o as Button; if (b != null) Press(b.Tag as string); });
            closeClick = new DelegateCommand<object>(o => Cancel());
            enterClick = new DelegateCommand<object>(o => Accept(false));
            btnDecimal.Content = _decimal;
        }

        #endregion Constructor

        #region Properties

        public static readonly DependencyProperty StateProperty =
            DependencyProperty.Register("State",
            typeof(NumericKeyboardState),
            typeof(NumericKeyboard),
            new FrameworkPropertyMetadata(NumericKeyboardState.Normal,
                new PropertyChangedCallback(StateChanged)));

        public NumericKeyboardState State
        {
            get { return (NumericKeyboardState)GetValue(StateProperty); }
            set { SetValue(StateProperty, value); }
        }

        /// <summary>The element (TextBox) the keypad edits.</summary>
        public FrameworkElement Target { get { return _target; } }

        /// <summary>Text currently shown as the value (buffer once typing started, otherwise the current value).</summary>
        public string Buffer { get { return _touched ? _buffer : _current; } }

        #endregion Properties

        #region Public Methods

        /// <summary>Resets the keypad for <paramref name="target"/>: title/unit/rules from the attached properties, current value from its text.</summary>
        public void Prepare(FrameworkElement target)
        {
            _target = target;
            TextBox tb = target as TextBox;
            _current = tb != null ? (tb.Text ?? string.Empty) : string.Empty;
            _buffer = string.Empty;
            _touched = false;
            _showError = false;
            IsAddress = NumericKeyboardBase.GetIsAddress(target);
            _allowNegative = !IsAddress && NumericKeyboardBase.GetAllowNegative(target);
            _validator = NumericKeyboardBase.GetValidator(target);
            _hint = NumericKeyboardBase.GetHint(target);

            string unit = NumericKeyboardBase.GetUnit(target) ?? string.Empty;
            txtTitle.Text = NumericKeyboardBase.GetTitle(target) ?? string.Empty;
            txtUnit.Text = unit;
            txtCurrent.Text = _current.Length == 0 ? "Current: (empty)" : "Current: " + _current + (unit.Length > 0 ? " " + unit : string.Empty);

            // +/- only where negatives are valid; otherwise 0 takes its cell.
            btnNegate.Visibility = _allowNegative ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(btnZero, _allowNegative ? 1 : 0);
            Grid.SetColumnSpan(btnZero, _allowNegative ? 1 : 2);
            Grid.SetColumn(btnDecimal, 2);
            btnDecimal.Content = IsAddress ? "." : _decimal;

            Refresh();
        }

        /// <summary>Applies one key: "0".."9", "DOT", "BACK", "CLEAR", "NEG".</summary>
        public void Press(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            switch (key)
            {
                case "BACK":
                    if (!_touched) { _buffer = _current; _touched = true; }
                    if (_buffer.Length > 0) _buffer = _buffer.Substring(0, _buffer.Length - 1);
                    if (_buffer == "-") _buffer = string.Empty;
                    break;
                case "CLEAR":
                    _buffer = string.Empty;
                    _touched = true;
                    break;
                case "NEG":
                    if (!_allowNegative) return;
                    if (!_touched) { _buffer = _current; _touched = true; }
                    _buffer = _buffer.StartsWith("-") ? _buffer.Substring(1) : "-" + _buffer;
                    break;
                case "DOT":
                    StartTyping();
                    if (IsAddress)
                    {
                        if (_buffer.Length >= AddressMaxLength) return;
                        _buffer += ".";
                        break;
                    }
                    if (_buffer.Contains(_decimal) || _buffer.Length >= MaxLength) return;
                    if (_buffer.Length == 0 || _buffer == "-") _buffer += "0";
                    _buffer += _decimal;
                    break;
                default:
                    if (IsAddress)
                    {
                        // Host names from a physical keyboard: letters, digits and '-' as typed (no leading-zero rule).
                        if (key.Length != 1 || !(char.IsLetterOrDigit(key[0]) || key[0] == '-')) return;
                        StartTyping();
                        if (_buffer.Length >= AddressMaxLength) return;
                        _buffer += key;
                        break;
                    }
                    if (key.Length != 1 || key[0] < '0' || key[0] > '9') return;
                    StartTyping();
                    if (_buffer.Length >= MaxLength) return;
                    if (_buffer == "0") _buffer = key;                // no leading zeros
                    else if (_buffer == "-0") _buffer = "-" + key;
                    else _buffer += key;
                    break;
            }
            Refresh();
        }

        /// <summary>
        /// OK / Enter. Untouched: closes without changing the value. Otherwise validates and, if valid, commits
        /// (NumericKeyboardBase writes the text and raises the TextBox's Enter path). Returns false when rejected.
        /// </summary>
        public bool Accept(bool moveNext)
        {
            if (_target == null) { HideKeyboard(); return true; }
            if (!_touched)
            {
                NumericKeyboardBase.CloseWithoutChange(_target, moveNext);
                return true;
            }

            string error = Validate(_buffer);
            if (error != null)
            {
                _showError = true;
                Refresh();
                return false;
            }
            NumericKeyboardBase.Commit(_target, _buffer, moveNext);
            return true;
        }

        public void Cancel()
        {
            State = NumericKeyboardState.Hidden;
        }

        /// <summary>Closes the keypad (no animation: opening/closing must feel instant on the touchscreen).</summary>
        public void HideKeyboard()
        {
            IsOpen = false;
        }

        /// <summary>Kept for API compatibility (window moves); Popup placement follows its target on reopen.</summary>
        public void LocationChange()
        {
        }

        #endregion Public Methods

        #region Private Methods

        private static void StateChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            NumericKeyboard ctrl = (NumericKeyboard)element;

            if ((NumericKeyboardState)e.NewValue == NumericKeyboardState.Normal)
            {
                ctrl.IsOpen = true;
            }
            else if ((NumericKeyboardState)e.NewValue == NumericKeyboardState.Hidden)
            {
                if (ctrl.IsOpen)
                    ctrl.HideKeyboard();
            }
        }

        private void StartTyping()
        {
            if (!_touched) { _buffer = string.Empty; _touched = true; }   // first key replaces the current value
        }

        private string Validate(string text)
        {
            if (_validator != null)
            {
                try { return _validator(text); }
                catch { return "Invalid value"; }
            }
            if (text.Length == 0) return null;
            double v;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out v) ? null : "Numbers only";
        }

        private void Refresh()
        {
            if (_touched)
            {
                txtDisplay.Text = _buffer.Length == 0 ? "empty" : _buffer;
                txtDisplay.Foreground = _buffer.Length == 0 ? TextPlaceholder : TextNormal;
            }
            else
            {
                txtDisplay.Text = _current.Length == 0 ? "empty" : _current;
                txtDisplay.Foreground = TextPlaceholder;
            }

            string error = _showError ? Validate(_buffer) : null;
            if (error == null) _showError = false;

            if (error != null)
            {
                txtMessage.Text = error;
                txtMessage.Foreground = ErrorBrush;
                bdDisplay.Background = DisplayErrorBg;
                bdDisplay.BorderBrush = DisplayErrorBorder;
            }
            else
            {
                string hint = null;
                if (_hint != null) { try { hint = _hint(); } catch { hint = null; } }
                txtMessage.Text = string.IsNullOrEmpty(hint) ? string.Empty : "Allowed: " + hint;
                txtMessage.Foreground = HintBrush;
                bdDisplay.Background = DisplayNormalBg;
                bdDisplay.BorderBrush = DisplayNormalBorder;
            }
        }

        private void Key_Click(object sender, RoutedEventArgs e)
        {
            Button b = sender as Button;
            if (b != null) Press(b.Tag as string);
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            Accept(false);
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            Cancel();
        }

        private static Brush Frozen(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        #endregion Private Methods
    }
}
