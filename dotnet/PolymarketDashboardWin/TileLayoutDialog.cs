using System.Text.Json;

namespace PolymarketDashboard;

/// <summary>
/// Tile layout: which cards are visible and how the panes are split. Every card registers with a
/// stable key and this dialog toggles them; sizes are the splitters' fractions (persisted as well).
/// </summary>
public sealed class TileLayoutDialog : Form
{
    private readonly CheckedListBox _list = new()
    {
        Dock = DockStyle.Fill,
        CheckOnClick = true,
        BorderStyle = BorderStyle.None,
        BackColor = Theme.Bg2,
        ForeColor = Theme.Text,
        IntegralHeight = false,
    };

    /// <summary>Hidden keys as currently ticked. Computed on demand so it does not depend on
    /// FormClosed firing (it does not for a dialog that was never shown modally).</summary>
    public IReadOnlyList<string> SelectedHidden()
    {
        var hidden = new List<string>();
        for (var i = 0; i < _list.Items.Count; i++)
            if (!_list.GetItemChecked(i) && _list.Items[i] is TileItem tile) hidden.Add(tile.Key);
        return hidden;
    }

    public TileLayoutDialog(IReadOnlyList<(string Key, string Title, bool Visible)> tiles,
        IReadOnlyList<string> hidden)
    {
        Text = I18n.T("tilesTitle");
        Size = new Size(360, 420);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Ui;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;

        foreach (var tile in tiles)
            _list.Items.Add(new TileItem(tile.Key, tile.Title), tile.Visible);

        var hint = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 46,
            ForeColor = Theme.Text3,
            Text = I18n.T("tilesHint"),
        };

        var ok = new Button { Text = I18n.T("saveBtn"), DialogResult = DialogResult.OK, Dock = DockStyle.Right, Width = 120 };
        var cancel = new Button { Text = I18n.T("cancelBtn"), DialogResult = DialogResult.Cancel, Dock = DockStyle.Right, Width = 100 };
        var buttons = new Panel { Dock = DockStyle.Bottom, Height = 40 };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);

        Controls.Add(_list);
        Controls.Add(hint);
        Controls.Add(buttons);

        AcceptButton = ok;
        CancelButton = cancel;
    }

    private sealed record TileItem(string Key, string Title)
    {
        public override string ToString() => Title;
    }
}
