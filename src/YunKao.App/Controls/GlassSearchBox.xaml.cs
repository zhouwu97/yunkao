using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace YunKao.Controls;

public sealed partial class GlassSearchBox : UserControl
{
    public GlassSearchBox() => InitializeComponent();

    public event TextChangedEventHandler? TextChanged;

    public string Text { get => Input.Text; set => Input.Text = value; }

    /// <summary>占位文字，同时作为辅助功能名称和提示。</summary>
    public string Placeholder
    {
        get => Input.PlaceholderText;
        set
        {
            Input.PlaceholderText = value;
            AutomationProperties.SetName(Input, value);
            ToolTipService.SetToolTip(Input, value + " (Ctrl+F)");
        }
    }

    public void FocusInput(bool selectAll = false)
    {
        Input.Focus(FocusState.Keyboard);
        if (selectAll) Input.SelectAll();
    }

    private void OnInputChanged(object sender, TextChangedEventArgs args) => TextChanged?.Invoke(this, args);
}
