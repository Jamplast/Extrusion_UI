using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ExtrusionUI.VirtualKeyboard.Control
{
    public static class NumericKeyboardBase
    {
        #region Private data

        private static NumericKeyboard _numericKeyboard;
        private static readonly double MinimumWidth = 180.0;
        private static readonly double MinimumHeight = 200.0;

        // True while Commit raises the synthetic Enter on the target (so the class handlers let it through and the
        // KeyDown handler knows whether to move to the next field).
        private static bool _raisingSyntheticEnter;
        private static bool _syntheticMoveNext;

        #endregion Private data

        #region Construction

        static NumericKeyboardBase()
        {
            // Class handlers run before any instance handler (e.g. InputBindingsManager's Enter handler), so while the
            // keypad is open, physical keys go to the keypad buffer instead of editing the TextBox.
            EventManager.RegisterClassHandler(typeof(System.Windows.Controls.TextBox), UIElement.PreviewKeyDownEvent,
                new KeyEventHandler(OnClassPreviewKeyDown));
            EventManager.RegisterClassHandler(typeof(System.Windows.Controls.TextBox), UIElement.PreviewTextInputEvent,
                new TextCompositionEventHandler(OnClassPreviewTextInput));
        }

        #endregion Construction

        #region Keypad content Attached Properties

        /// <summary>Field name shown at the top of the keypad.</summary>
        public static readonly DependencyProperty TitleProperty =
            DependencyProperty.RegisterAttached("Title", typeof(string), typeof(NumericKeyboardBase), new FrameworkPropertyMetadata(null));
        public static string GetTitle(DependencyObject element) { return (string)element.GetValue(TitleProperty); }
        public static void SetTitle(DependencyObject element, string value) { element.SetValue(TitleProperty, value); }

        /// <summary>Unit shown next to the typed value.</summary>
        public static readonly DependencyProperty UnitProperty =
            DependencyProperty.RegisterAttached("Unit", typeof(string), typeof(NumericKeyboardBase), new FrameworkPropertyMetadata(null));
        public static string GetUnit(DependencyObject element) { return (string)element.GetValue(UnitProperty); }
        public static void SetUnit(DependencyObject element, string value) { element.SetValue(UnitProperty, value); }

        /// <summary>Shows the +/- key.</summary>
        public static readonly DependencyProperty AllowNegativeProperty =
            DependencyProperty.RegisterAttached("AllowNegative", typeof(bool), typeof(NumericKeyboardBase), new FrameworkPropertyMetadata(false));
        public static bool GetAllowNegative(DependencyObject element) { return (bool)element.GetValue(AllowNegativeProperty); }
        public static void SetAllowNegative(DependencyObject element, bool value) { element.SetValue(AllowNegativeProperty, value); }

        /// <summary>Validates the typed text before it is committed: null = valid, otherwise the message shown in the keypad.</summary>
        public static readonly DependencyProperty ValidatorProperty =
            DependencyProperty.RegisterAttached("Validator", typeof(Func<string, string>), typeof(NumericKeyboardBase), new FrameworkPropertyMetadata(null));
        public static Func<string, string> GetValidator(DependencyObject element) { return (Func<string, string>)element.GetValue(ValidatorProperty); }
        public static void SetValidator(DependencyObject element, Func<string, string> value) { element.SetValue(ValidatorProperty, value); }

        /// <summary>Allowed-range text shown under the value (evaluated each time the keypad opens).</summary>
        public static readonly DependencyProperty HintProperty =
            DependencyProperty.RegisterAttached("Hint", typeof(Func<string>), typeof(NumericKeyboardBase), new FrameworkPropertyMetadata(null));
        public static Func<string> GetHint(DependencyObject element) { return (Func<string>)element.GetValue(HintProperty); }
        public static void SetHint(DependencyObject element, Func<string> value) { element.SetValue(HintProperty, value); }

        /// <summary>
        /// Address entry (PLC host): the "." key may be used more than once (always "."; dotted IPs), up to 64 characters,
        /// and physical letters/"-" are accepted too (host names). Off by default: numeric fields are unchanged.
        /// </summary>
        public static readonly DependencyProperty IsAddressProperty =
            DependencyProperty.RegisterAttached("IsAddress", typeof(bool), typeof(NumericKeyboardBase), new FrameworkPropertyMetadata(false));
        public static bool GetIsAddress(DependencyObject element) { return (bool)element.GetValue(IsAddressProperty); }
        public static void SetIsAddress(DependencyObject element, bool value) { element.SetValue(IsAddressProperty, value); }

        #endregion Keypad content Attached Properties

        #region Public Attached Properties

        /// <summary>
        /// Placement
        /// </summary>
        public static readonly DependencyProperty PlacementProperty =
            DependencyProperty.RegisterAttached("Placement",
            typeof(PlacementMode),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(PlacementMode.Bottom,
                new PropertyChangedCallback(NumericKeyboardBase.OnPlacementChanged)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static PlacementMode GetPlacement(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (PlacementMode)element.GetValue(PlacementProperty);
        }

        public static void SetPlacement(DependencyObject element, PlacementMode value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(PlacementProperty, value);
        }

        /// <summary>
        /// PlacementTarget
        /// </summary>
        public static readonly DependencyProperty PlacementTargetProperty =
           DependencyProperty.RegisterAttached("PlacementTarget",
           typeof(UIElement),
           typeof(NumericKeyboardBase),
           new FrameworkPropertyMetadata(null,
               new PropertyChangedCallback(NumericKeyboardBase.OnPlacementTargetChanged)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static UIElement GetPlacementTarget(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (UIElement)element.GetValue(PlacementTargetProperty);
        }

        public static void SetPlacementTarget(DependencyObject element, UIElement value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(PlacementTargetProperty, value);
        }

        /// <summary>
        /// PlacementRectangle
        /// </summary>
        public static readonly DependencyProperty PlacementRectangleProperty =
            DependencyProperty.RegisterAttached("PlacementRectangle",
            typeof(Rect),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(Rect.Empty,
                new PropertyChangedCallback(NumericKeyboardBase.OnPlacementRectangleChanged)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static Rect GetPlacementRectangle(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (Rect)element.GetValue(PlacementRectangleProperty);
        }

        public static void SetPlacementRectangle(DependencyObject element, Rect value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(PlacementRectangleProperty, value);
        }

        /// <summary>
        /// HorizontalOffset
        /// </summary>
        public static readonly DependencyProperty HorizontalOffsetProperty =
            DependencyProperty.RegisterAttached("HorizontalOffset",
            typeof(double),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(0.0,
                new PropertyChangedCallback(NumericKeyboardBase.OnHorizontalOffsetChanged)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static double GetHorizontalOffset(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (double)element.GetValue(HorizontalOffsetProperty);
        }

        public static void SetHorizontalOffset(DependencyObject element, double value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(HorizontalOffsetProperty, value);
        }

        /// <summary>
        /// VerticalOffset
        /// </summary>
        public static readonly DependencyProperty VerticalOffsetProperty =
            DependencyProperty.RegisterAttached("VerticalOffset",
            typeof(double),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(0.0,
                new PropertyChangedCallback(NumericKeyboardBase.OnVerticalOffsetChanged)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static double GetVerticalOffset(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (double)element.GetValue(VerticalOffsetProperty);
        }

        public static void SetVerticalOffset(DependencyObject element, double value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(VerticalOffsetProperty, value);
        }

        /// <summary>
        /// CustomPopupPlacementCallback
        /// </summary>
        public static readonly DependencyProperty CustomPopupPlacementCallbackProperty =
            DependencyProperty.RegisterAttached("CustomPopupPlacementCallback",
            typeof(CustomPopupPlacementCallback),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(null,
                new PropertyChangedCallback(NumericKeyboardBase.OnCustomPopupPlacementCallbackChanged)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static CustomPopupPlacementCallback GetCustomPopupPlacementCallback(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (CustomPopupPlacementCallback)element.GetValue(CustomPopupPlacementCallbackProperty);
        }

        public static void SetCustomPopupPlacementCallback(DependencyObject element, CustomPopupPlacementCallback value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(CustomPopupPlacementCallbackProperty, value);
        }

        /// <summary>
        /// State
        /// </summary>
        public static readonly DependencyProperty StateProperty =
            DependencyProperty.RegisterAttached("State",
            typeof(NumericKeyboardState),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(NumericKeyboardState.Normal,
                new PropertyChangedCallback(NumericKeyboardBase.OnStateChanged)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static NumericKeyboardState GetState(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (NumericKeyboardState)element.GetValue(StateProperty);
        }

        public static void SetState(DependencyObject element, NumericKeyboardState value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(StateProperty, value);
        }

        /// <summary>
        /// Height
        /// </summary>
        public static readonly DependencyProperty HeightProperty =
            DependencyProperty.RegisterAttached("Height",
            typeof(double),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(MinimumHeight,
                new PropertyChangedCallback(NumericKeyboardBase.OnHeightChanged),
                new CoerceValueCallback(NumericKeyboardBase.CoerceHeight)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static double GetHeight(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (double)element.GetValue(HeightProperty);
        }

        public static void SetHeight(DependencyObject element, double value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(HeightProperty, value);
        }

        /// <summary>
        /// Width
        /// </summary>
        public static readonly DependencyProperty WidthProperty =
            DependencyProperty.RegisterAttached("Width",
            typeof(double),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(MinimumWidth,
                new PropertyChangedCallback(NumericKeyboardBase.OnWidthChanged),
                new CoerceValueCallback(NumericKeyboardBase.CoerceWidth)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static double GetWidth(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (double)element.GetValue(WidthProperty);
        }

        public static void SetWidth(DependencyObject element, double value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(WidthProperty, value);
        }

        /// <summary>
        /// IsEnabled
        /// </summary>
        public static readonly DependencyProperty IsEnabledProperty =
            DependencyProperty.RegisterAttached("IsEnabled",
            typeof(bool),
            typeof(NumericKeyboardBase),
            new FrameworkPropertyMetadata(false,
                new PropertyChangedCallback(NumericKeyboardBase.OnIsEnabledChanged)));

        [AttachedPropertyBrowsableForType(typeof(FrameworkElement))]
        public static bool GetIsEnabled(DependencyObject element)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            return (bool)element.GetValue(IsEnabledProperty);
        }

        public static void SetIsEnabled(DependencyObject element, bool value)
        {
            if (element == null)
                throw new ArgumentNullException("element");

            element.SetValue(IsEnabledProperty, value);
        }

        #endregion Public Attached Properties

        #region Private Methods

        /// <summary>
        /// PropertyChangedCallback method for Placement Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnPlacementChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.Placement = NumericKeyboardBase.GetPlacement(frameworkElement);
            }
        }

        /// <summary>
        /// PropertyChangedCallback method for PlacementTarget Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnPlacementTargetChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.PlacementTarget = NumericKeyboardBase.GetPlacementTarget(frameworkElement);
            }
        }

        /// <summary>
        /// PropertyChangedCallback method for PlacementRectangle Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnPlacementRectangleChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.PlacementRectangle = NumericKeyboardBase.GetPlacementRectangle(frameworkElement);
            }
        }

        /// <summary>
        /// PropertyChangedCallback method for HorizontalOffset Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnHorizontalOffsetChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.HorizontalOffset = NumericKeyboardBase.GetHorizontalOffset(frameworkElement);
            }
        }

        /// <summary>
        /// PropertyChangedCallback method for VerticalOffset Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnVerticalOffsetChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.VerticalOffset = NumericKeyboardBase.GetVerticalOffset(frameworkElement);
            }
        }

        /// <summary>
        /// PropertyChangedCallback method for CustomPopupPlacementCallback Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnCustomPopupPlacementCallbackChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.CustomPopupPlacementCallback = NumericKeyboardBase.GetCustomPopupPlacementCallback(frameworkElement);
            }
        }

        /// <summary>
        /// PropertyChangedCallback method for State Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnStateChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.State = NumericKeyboardBase.GetState(frameworkElement);
            }
        }

        /// <summary>
        /// PropertyChangedCallback method for Height Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnHeightChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.Height = NumericKeyboardBase.GetHeight(frameworkElement);
            }
        }

        /// <summary>
        /// CoerceValueCallback method for Height Attached Property
        /// </summary>
        /// <param name="d"></param>
        /// <param name="value"></param>
        /// <returns></returns>
        private static object CoerceHeight(DependencyObject d, object value)
        {
            if ((double)value < NumericKeyboardBase.MinimumHeight)
                return NumericKeyboardBase.MinimumHeight;

            return value;
        }

        /// <summary>
        /// PropertyChangedCallback method for Width Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnWidthChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            if ((frameworkElement != null) && (NumericKeyboardBase._numericKeyboard != null))
            {
                _numericKeyboard.Width = NumericKeyboardBase.GetWidth(frameworkElement);
            }
        }

        /// <summary>
        /// CoerceValueCallback method for Width Attached Property
        /// </summary>
        /// <param name="d"></param>
        /// <param name="value"></param>
        /// <returns></returns>
        private static object CoerceWidth(DependencyObject d, object value)
        {
            if ((double)value < NumericKeyboardBase.MinimumWidth)
                return NumericKeyboardBase.MinimumWidth;

            return value;
        }

        /// <summary>
        /// PropertyChangedCallback method for IsEnabled Attached Property
        /// </summary>
        /// <param name="element"></param>
        /// <param name="e"></param>
        private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement frameworkElement = element as FrameworkElement;

            // Attach & detach handlers for events GotKeyboardFocus, LostKeyboardFocus, MouseDown, and SizeChanged
            if (frameworkElement != null)
            {
                if (((bool)e.NewValue == true) && ((bool)e.OldValue == false))
                {
                    frameworkElement.AddHandler(FrameworkElement.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(frameworkElement_GotKeyboardFocus), true);
                    frameworkElement.AddHandler(FrameworkElement.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(frameworkElement_LostKeyboardFocus), true);
                    frameworkElement.AddHandler(FrameworkElement.MouseDownEvent, new MouseButtonEventHandler(frameworkElement_MouseDown), true);
                    frameworkElement.AddHandler(FrameworkElement.MouseUpEvent, new MouseButtonEventHandler(frameworkElement_MouseUp), true);
                    frameworkElement.AddHandler(FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(frameworkElement_SizeChanged), true);
                    frameworkElement.AddHandler(FrameworkElement.KeyDownEvent, new KeyEventHandler(frameworkElement_KeyboardDown), true);
                }
                else if (((bool)e.NewValue == false) && ((bool)e.OldValue == true))
                {
                    frameworkElement.RemoveHandler(FrameworkElement.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(frameworkElement_GotKeyboardFocus));
                    frameworkElement.RemoveHandler(FrameworkElement.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(frameworkElement_LostKeyboardFocus));
                    frameworkElement.RemoveHandler(FrameworkElement.MouseDownEvent, new MouseButtonEventHandler(frameworkElement_MouseDown));
                    frameworkElement.RemoveHandler(FrameworkElement.MouseUpEvent, new MouseButtonEventHandler(frameworkElement_MouseUp));
                    frameworkElement.RemoveHandler(FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler(frameworkElement_SizeChanged));
                    frameworkElement.RemoveHandler(FrameworkElement.KeyDownEvent, new KeyEventHandler(frameworkElement_KeyboardDown));
                }
            }

            Window currentWindow = Window.GetWindow(element);

            // Attach or detach handler for event LocationChanged
            if (currentWindow != null)
            {
                if (((bool)e.NewValue == true) && ((bool)e.OldValue == false))
                {
                    currentWindow.LocationChanged += currentWindow_LocationChanged;
                }
                else if (((bool)e.NewValue == false) && ((bool)e.OldValue == true))
                {
                    currentWindow.LocationChanged -= currentWindow_LocationChanged;
                }
            }
        }

        /// <summary>
        /// Event handler for Keyboard key down
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void frameworkElement_KeyboardDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                FrameworkElement frameworkElement = sender as FrameworkElement;

                if (frameworkElement != null)
                {
                    if (NumericKeyboardBase._numericKeyboard != null)
                    {
                        // Retrieves the setting for the State property
                        NumericKeyboardBase.SetState(frameworkElement, _numericKeyboard.State);
                        _numericKeyboard.HideKeyboard();
                    }

                    // Enter commits (InputBindingsManager / keypad) and moves on to the next field, unless the value
                    // was rejected or the keypad's touch OK asked to stay.
                    bool moveNext = _raisingSyntheticEnter ? _syntheticMoveNext : true;
                    if (moveNext && !System.Windows.Controls.Validation.GetHasError(frameworkElement))
                        MoveToNext(frameworkElement);
                }
            }
        }

        private static void MoveToNext(FrameworkElement element)
        {
            element.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (element.IsKeyboardFocusWithin)
                    element.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>Routes physical keys to the open keypad (digits/decimal/minus arrive as text input).</summary>
        private static void OnClassPreviewKeyDown(object sender, KeyEventArgs e)
        {
            NumericKeyboard kb = KeypadFor(sender);
            if (kb == null) return;

            switch (e.Key)
            {
                case Key.Enter:
                    kb.Accept(true);
                    e.Handled = true;
                    break;
                case Key.Escape:
                    kb.Cancel();
                    e.Handled = true;
                    break;
                case Key.Back:
                    kb.Press("BACK");
                    e.Handled = true;
                    break;
                case Key.Delete:
                    kb.Press("CLEAR");
                    e.Handled = true;
                    break;
                case Key.Space:
                    e.Handled = true;
                    break;
                case Key.V:
                case Key.X:
                case Key.Z:
                case Key.Y:
                    if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) e.Handled = true;   // no clipboard edits behind the keypad
                    break;
            }
        }

        private static void OnClassPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            NumericKeyboard kb = KeypadFor(sender);
            if (kb == null || string.IsNullOrEmpty(e.Text)) return;

            foreach (char c in e.Text)
            {
                if (kb.IsAddress && c != '.' && c != ',') kb.Press(c.ToString());   // letters, digits, '-' (host names)
                else if (c >= '0' && c <= '9') kb.Press(c.ToString());
                else if (c == '.' || c == ',') kb.Press("DOT");
                else if (c == '-') kb.Press("NEG");
            }
            e.Handled = true;
        }

        /// <summary>The keypad when it is open for <paramref name="sender"/>, else null.</summary>
        private static NumericKeyboard KeypadFor(object sender)
        {
            if (_raisingSyntheticEnter) return null;
            NumericKeyboard kb = _numericKeyboard;
            if (kb == null || !kb.IsOpen || !ReferenceEquals(kb.Target, sender)) return null;
            return kb;
        }

        /// <summary>
        /// Called by the keypad's OK with an already validated value: writes it into the TextBox and commits it through
        /// the TextBox's own Enter path (InputBindingsManager.UpdateSource, the item's EnterCommand KeyBinding and the
        /// binding's validation rule), exactly as a typed value + Enter did before.
        /// </summary>
        internal static void Commit(FrameworkElement element, string text, bool moveNext)
        {
            if (_numericKeyboard != null) _numericKeyboard.HideKeyboard();

            System.Windows.Controls.TextBox tb = element as System.Windows.Controls.TextBox;
            if (tb == null) return;

            tb.Text = text;
            tb.CaretIndex = tb.Text.Length;

            PresentationSource source = PresentationSource.FromVisual(tb);
            if (source == null)
            {
                System.Windows.Data.BindingExpression be = System.Windows.Data.BindingOperations.GetBindingExpression(tb, System.Windows.Controls.TextBox.TextProperty);
                if (be != null) be.UpdateSource();
                return;
            }

            _raisingSyntheticEnter = true;
            _syntheticMoveNext = moveNext;
            try
            {
                KeyEventArgs preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                tb.RaiseEvent(preview);
                if (!preview.Handled)
                {
                    KeyEventArgs down = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent };
                    tb.RaiseEvent(down);
                }
            }
            finally
            {
                _raisingSyntheticEnter = false;
                _syntheticMoveNext = false;
            }
        }

        /// <summary>OK/Enter without any typing: just close (and move on for a physical Enter).</summary>
        internal static void CloseWithoutChange(FrameworkElement element, bool moveNext)
        {
            if (_numericKeyboard != null) _numericKeyboard.HideKeyboard();
            if (moveNext) MoveToNext(element);
        }


        /// <summary>
        /// Event handler for GotKeyboardFocus
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void frameworkElement_GotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        {
            FrameworkElement frameworkElement = sender as FrameworkElement;

            if (frameworkElement != null)
            {
                if (NumericKeyboardBase._numericKeyboard == null)
                {
                    _numericKeyboard = new NumericKeyboard();

                    // Set all the necessary properties
                    _numericKeyboard.Placement = NumericKeyboardBase.GetPlacement(frameworkElement);
                    _numericKeyboard.PlacementTarget = NumericKeyboardBase.GetPlacementTarget(frameworkElement);
                    _numericKeyboard.PlacementRectangle = NumericKeyboardBase.GetPlacementRectangle(frameworkElement);
                    _numericKeyboard.HorizontalOffset = NumericKeyboardBase.GetHorizontalOffset(frameworkElement);
                    _numericKeyboard.VerticalOffset = NumericKeyboardBase.GetVerticalOffset(frameworkElement);
                    _numericKeyboard.StaysOpen = true;
                    _numericKeyboard.CustomPopupPlacementCallback = NumericKeyboardBase.GetCustomPopupPlacementCallback(frameworkElement);
                    _numericKeyboard.State = NumericKeyboardBase.GetState(frameworkElement);
                    _numericKeyboard.Height = NumericKeyboardBase.GetHeight(frameworkElement);
                    _numericKeyboard.Width = NumericKeyboardBase.GetWidth(frameworkElement);
                    _numericKeyboard.Prepare(frameworkElement);

                    if (NumericKeyboardBase.GetState(frameworkElement) == NumericKeyboardState.Normal)
                        NumericKeyboardBase._numericKeyboard.IsOpen = true;
                }

            }
        }

        /// <summary>
        /// Event handler for LostKeyboardFocus
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void frameworkElement_LostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        {

            FrameworkElement frameworkElement = sender as FrameworkElement;

            if (frameworkElement != null)
            {
                if (NumericKeyboardBase._numericKeyboard != null)
                {
                    // Retrieves the setting for the State property
                    NumericKeyboardBase.SetState(frameworkElement, _numericKeyboard.State);

                    NumericKeyboardBase._numericKeyboard.IsOpen = false;
                    NumericKeyboardBase._numericKeyboard.State = NumericKeyboardState.Hidden;
                    NumericKeyboardBase._numericKeyboard = null;
                }


            }
        }

        /// <summary>
        /// Event handler for MouseDown
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void frameworkElement_MouseDown(object sender, MouseButtonEventArgs e)
        {
            FrameworkElement frameworkElement = sender as FrameworkElement;

            if (frameworkElement != null)
            {
                if (NumericKeyboardBase._numericKeyboard != null)
                {
                    if (!NumericKeyboardBase._numericKeyboard.IsOpen)
                        NumericKeyboardBase._numericKeyboard.Prepare(frameworkElement);   // fresh buffer / current value on reopen
                    NumericKeyboardBase._numericKeyboard.State = NumericKeyboardState.Normal;
                    NumericKeyboardBase._numericKeyboard.IsOpen = true;

                    if (frameworkElement is System.Windows.Controls.TextBox)
                    {
                        ((System.Windows.Controls.TextBox)frameworkElement).SelectAll();
                    }
                }
            }
        }

        /// <summary>
        /// Event handler for MouseDown
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void frameworkElement_MouseUp(object sender, MouseButtonEventArgs e)
        {
            FrameworkElement frameworkElement = sender as FrameworkElement;

            if (frameworkElement != null)
            {
                if (frameworkElement is System.Windows.Controls.TextBox)
                {
                    ((System.Windows.Controls.TextBox)frameworkElement).SelectAll();
                }
            }
        }

        /// <summary>
        /// Event handler for SizeChanged
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void frameworkElement_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            FrameworkElement frameworkElement = sender as FrameworkElement;

            if (frameworkElement != null)
            {
                if (NumericKeyboardBase._numericKeyboard != null &&
                    NumericKeyboardBase._numericKeyboard.State == NumericKeyboardState.Normal)
                {
                    NumericKeyboardBase._numericKeyboard.LocationChange();
                }
            }
        }

        /// <summary>
        /// Event handler for LocationChanged
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void currentWindow_LocationChanged(object sender, EventArgs e)
        {
            FrameworkElement frameworkElement = sender as FrameworkElement;

            if (frameworkElement != null)
            {
                if (NumericKeyboardBase._numericKeyboard != null &&
                    NumericKeyboardBase._numericKeyboard.State == NumericKeyboardState.Normal)
                {
                    NumericKeyboardBase._numericKeyboard.LocationChange();
                }
            }
        }

        #endregion Private Methods
    }


}

