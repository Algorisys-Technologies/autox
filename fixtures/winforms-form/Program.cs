using System.Drawing;
using System.Windows.Forms;

// Fixture: the standard "customer form" in WinForms.
// Windowed controls (UIA/Win32 should see them), a DataGridView (UIA grid), and a
// GDI-painted panel (TextRenderer -> ExtTextOutW) that only the GDI hook driver can read.
ApplicationConfiguration.Initialize();
Application.Run(new CustomerForm());

internal sealed class CustomerForm : Form
{
    private readonly Label _status = new() { Name = "lblStatus", Text = "Status: ready", AutoSize = true, Location = new(16, 330) };

    public CustomerForm()
    {
        Text = "RPA Fixture - WinForms";
        Name = "CustomerForm";
        ClientSize = new Size(520, 360);

        var first = AddField("First name:", "txtFirst", 16);
        var last = AddField("Last name:", "txtLast", 48);

        var save = new Button { Name = "btnSave", Text = "Save", Location = new(16, 84), Width = 90 };
        save.Click += (_, _) => _status.Text = $"Status: saved {first.Text} {last.Text}";
        Controls.Add(save);

        var grid = new DataGridView
        {
            Name = "gridOrders", Location = new(16, 120), Size = new(300, 120),
            AllowUserToAddRows = false, ReadOnly = true,
        };
        grid.Columns.Add("order", "Order");
        grid.Columns.Add("amount", "Amount");
        grid.Rows.Add("INV1001", "120.00");
        grid.Rows.Add("INV1002", "75.50");
        grid.Rows.Add("INV1003", "310.25");
        Controls.Add(grid);

        var painted = new PaintedPanel { Name = "pnlPainted", Location = new(16, 250), Size = new(300, 70) };
        painted.Click += (_, _) => _status.Text = "Status: painted panel clicked";
        Controls.Add(painted);

        Controls.Add(_status);
    }

    private TextBox AddField(string caption, string name, int y)
    {
        Controls.Add(new Label { Text = caption, Location = new(16, y + 3), AutoSize = true });
        var tb = new TextBox { Name = name, Location = new(110, y), Width = 200 };
        Controls.Add(tb);
        return tb;
    }
}

/// <summary>Draws text with GDI (TextRenderer), like owner-drawn legacy controls. No child windows, no UIA children.</summary>
internal sealed class PaintedPanel : Panel
{
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.Clear(Color.LightYellow);
        TextRenderer.DrawText(e.Graphics, "Painted total: 505.75", Font, new Point(8, 8), Color.Black);
        TextRenderer.DrawText(e.Graphics, "Painted button: Approve", Font, new Point(8, 36), Color.DarkBlue);
    }
}
