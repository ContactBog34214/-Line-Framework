using Line.Framework.Graphics;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.Default.UIWidgets;

public class UIImage : UIWidget
{
    public DynamicValue<RgbaFloat> BackgroundColor { get; set; } = new RgbaFloat(0, 0, 0, 0);
    public DynamicValue<RgbaFloat> Color { get; set; } = new RgbaFloat(1, 1, 1, 1f);
    public DynamicValue<string> TextureId { get; set; } = "";
    internal ResourceManager Manager;

    public override async Task RendererContext(RendererContextArgs args)
    {
        var s = GetSizeOnScreen();
        if (s.X <= 0 && s.Y <= 0)
        {
            return;
        }
        var collector = args.Collector;

        //背景
        var BackgroundColor = this.BackgroundColor?.Value ?? new(0, 0, 0, 0);
        var tl = new Vertex(new(0, 0), BackgroundColor, new(0, 0));
        var tr = new Vertex(new((float)args.width, 0), BackgroundColor, new(1, 0));
        var bl = new Vertex(new(0, (float)args.height), BackgroundColor, new(0, 1));
        var br = new Vertex(
            new((float)args.width, (float)args.height),
            BackgroundColor,
            new(1, 1)
        );
        collector.DrawVertex([tl, tr, bl], this);
        collector.DrawVertex([tr, bl, br], this);

        //纹理
        var Resource = await Manager.GetResource<ResourceSetArg>(TextureId);
        if (Resource == null)
            return;
        var ResourceSet = Resource.ResourceSet;
        if (ResourceSet == null)
            return;

        var Color = this.Color?.Value ?? new(1, 1, 1, 1);
        var ttl = new Vertex(new(0, 0), Color, new(0, 0), ResourceSet);
        var ttr = new Vertex(new((float)args.width, 0), Color, new(1, 0), ResourceSet);
        var tbl = new Vertex(new(0, (float)args.height), Color, new(0, 1), ResourceSet);
        var tbr = new Vertex(
            new((float)args.width, (float)args.height),
            Color,
            new(1, 1),
            ResourceSet
        );
        collector.DrawVertex([ttl, ttr, tbl], this);
        collector.DrawVertex([ttr, tbl, tbr], this);
    }

    public UIImage(ResourceManager manager)
    {
        Manager = manager;
    }
}
