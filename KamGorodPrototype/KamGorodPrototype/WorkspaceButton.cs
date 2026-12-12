using System.Drawing.Drawing2D;

namespace KamGorodPrototype;

public class WorkspaceButton : Button
{
    private bool hovering;
    private bool pressed;

    public WorkspaceButton()
    {
        FlatStyle = FlatStyle.Flat;
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 12 || Height < 12) return;
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float scale = DeviceDpi / 96f;
        float d = 8 * scale;
        using var shape = new GraphicsPath();
        shape.AddArc(1, 1, d, d, 180, 90);
        shape.AddArc(Width - 2 - d, 1, d, d, 270, 90);
        shape.AddArc(Width - 2 - d, Height - 2 - d, d, d, 0, 90);
        shape.AddArc(1, Height - 2 - d, d, d, 90, 90);
        shape.CloseFigure();
        using var fill = new SolidBrush(BackColor);
        g.FillPath(fill, shape);
        if (Enabled && (pressed || hovering)) {
            using var tint = new SolidBrush(pressed ? Color.FromArgb(35, Color.Black) :
                Color.FromArgb(22, BackColor.GetBrightness() > .8 ? Color.Black : Color.White));
            g.FillPath(tint, shape);
        }
        bool upload = Name == "dropZone";
        if (FlatAppearance.BorderSize > 0 || Focused) {
            using var outline = new Pen(Focused ? Color.FromArgb(255, 174, 91) : FlatAppearance.BorderColor, scale);
            if (upload) outline.DashStyle = DashStyle.Dash;
            g.DrawPath(outline, shape);
        }
        var bounds = ClientRectangle;
        if (upload) {
            int x = (int)(Width * .11), y = Height / 2, u = (int)(scale * 5);
            using var pen = new Pen(ForeColor, 2 * scale);
            g.DrawLines(pen, new Point[] {new Point(x-u,y-u), new Point(x,y-2*u), new Point(x+u,y-u)});
            g.DrawLine(pen,x,y-2*u,x,y+u);
            g.DrawLines(pen, new Point[] {new Point(x-2*u,y),new Point(x-2*u,y+2*u),new Point(x+2*u,y+2*u),new Point(x+2*u,y)});
            bounds.X += 7*u;
            bounds.Width -= 7*u;
        }
        Color ink = Enabled || BackColor.R > 220 ? ForeColor : Color.FromArgb(179, 187, 200);
        TextRenderer.DrawText(g, Text, Font, bounds, ink, TextFormatFlags.HorizontalCenter |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        if (Name is "textTab" or "analysisTab") {
            using var pen = new Pen(ink, 3 * scale) { LineJoin = LineJoin.Round };
            float x = Width/2f, y = Height/2f - 47*scale;
            g.TranslateTransform(x,y);
            g.ScaleTransform(scale,scale);
            pen.Width = 3;
            if (Name == "textTab") {
                g.DrawPolygon(pen, new Point[] {new(-16,-21),new(5,-21),new(16,-10),new(16,21),new(-16,21)});
                g.DrawLine(pen,5,-21,5,-10);
                g.DrawLine(pen,5,-10,16,-10);
                for (int i=0;i<3;i++) g.DrawLine(pen,-10,-4+i*7,i==2?3:10,-4+i*7);
            } else {
                using var bars = new SolidBrush(ink);
                for (int i=0;i<3;i++) g.FillRectangle(bars,-19+14*i,5-12*i,10,15+12*i);
            }
            g.ResetTransform();
        }
    }
}
