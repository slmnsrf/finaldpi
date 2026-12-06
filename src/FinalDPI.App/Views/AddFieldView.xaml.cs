using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FinalDPI.App.ViewModels;

namespace FinalDPI.App.Views;

/// <summary>
/// "Sitelerim listesine ekle" / "Asla dokunma listesine ekle" field. Enter adds; Shift+Enter starts a new line;
/// a multi-line paste is added at once (paste-many, A6) and only rejected lines stay in the field.
/// </summary>
public partial class AddFieldView : UserControl
{
    public static readonly DependencyProperty FieldNameProperty = DependencyProperty.Register(
        nameof(FieldName), typeof(string), typeof(AddFieldView), new PropertyMetadata(""));

    public AddFieldView()
    {
        InitializeComponent();
        DataObject.AddPastingHandler(Input, OnPaste);
    }

    /// <summary>Accessible name of the text box (review #7).</summary>
    public string FieldName
    {
        get => (string)GetValue(FieldNameProperty);
        set => SetValue(FieldNameProperty, value);
    }

    public void FocusInput() => Input.Focus();

    private AddField? Field => DataContext as AddField;

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        if (Field?.AddCommand.CanExecute(null) == true) Field.AddCommand.Execute(null);
    }

    private void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (Field is null || !e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText)) return;
        var pasted = e.SourceDataObject.GetData(DataFormats.UnicodeText) as string ?? "";
        if (!pasted.Contains('\n', StringComparison.Ordinal)) return;
        e.CancelCommand();
        var current = Input.Text;
        var combined = string.IsNullOrWhiteSpace(current) ? pasted : current.TrimEnd() + Environment.NewLine + pasted;
        _ = Field.PasteAsync(combined);
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e) =>
        Placeholder.Visibility = Input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
}
