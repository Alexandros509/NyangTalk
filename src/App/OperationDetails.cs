using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NyangTalk.App.Controls;
using NyangTalk.App.Rendering;

namespace NyangTalk.App
{
    public sealed partial class MainForm
    {
        public void ShowDetails(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var dialog = new Form { Owner = this, Text = L("flow.details"), StartPosition = FormStartPosition.Manual, ShowInTaskbar = false,
                MinimumSize = new Size(300, 210), ClientSize = new Size(480, 330), Icon = (Icon)Icon.Clone() };
            var area = new ScrollArea { Dock = DockStyle.Fill };
            var body = new TextBox { Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, Text = text, WordWrap = true };
            var copy = new IconButton(IconKind.None); var close = new IconButton(IconKind.None); var result = new Label();
            area.Content.Controls.AddRange(new Control[] { body, copy, close, result }); dialog.Controls.Add(area);
            Action layout = () => {
                int width = Math.Max(100, area.ContentWidth - 28), y = 14;
                int height = Math.Min(50000, Math.Max(dialog.Font.Height * 3, TextRenderer.MeasureText(body.Text, dialog.Font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height + 16));
                body.SetBounds(14, y, width, height); y += height + 12;
                foreach (var button in new[] { copy, close }) { button.SetBounds(14, y, width, dialog.Font.Height + 18); y += button.Height + 8; }
                result.SetBounds(14, y, width, dialog.Font.Height * 2 + 8); area.SetContentHeight(y + result.Height + 14);
            };
            Action style = () => {
                dialog.Font = Font; copy.Text = copy.PillText = L("menu.copy"); close.Text = close.PillText = L("flow.close");
                copy.AccessibleName = copy.Text; close.AccessibleName = close.Text;
                var palette = Palette.From(CurrentStyle.Theme); dialog.BackColor = palette.Back; area.Pal = palette;
                foreach (Control c in area.Content.Controls) { c.Font = Font; c.BackColor = palette.Back; c.ForeColor = RenderStyle.C(CurrentStyle.Theme.Text); }
                foreach (var button in new[] { copy, close }) { button.Pill = true; button.PillFill = button.PillHover = button.PillDown = RenderStyle.C(CurrentStyle.Theme.OtherBubble); button.PillBorder = RenderStyle.C(CurrentStyle.Theme.Border); }
                layout();
            };
            copy.Click += (s, e) => { try { Clipboard.SetText(body.Text); result.Text = L("diag.copied"); } catch (ExternalException) { result.Text = L("diag.copyFailed"); } };
            close.Click += (s, e) => dialog.Close(); dialog.CancelButton = close;
            area.Resize += (s, e) => layout(); _prefs.Changed += style;
            dialog.Disposed += (s, e) => _prefs.Changed -= style;
            style(); Placement.Beside(dialog, this); dialog.Show(this);
        }
    }
}
