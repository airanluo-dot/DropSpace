using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace DropSpace.App.Views;

internal static class CardListMotion
{
    internal static void Reveal(UIElement list, bool reducedMotion)
    {
        var visual = ElementCompositionPreview.GetElementVisual(list);
        if (reducedMotion)
        {
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1;
            return;
        }

        // The first frame is already legible. No removal animation of a stale
        // result can obscure the next selection or hold input until completion.
        var compositor = visual.Compositor;
        using var offset = compositor.CreateVector3KeyFrameAnimation();
        using var fade = compositor.CreateScalarKeyFrameAnimation();
        using var ease = compositor.CreateCubicBezierEasingFunction(new(.2f, .8f), new(.22f, 1));
        offset.InsertKeyFrame(0, new Vector3(0, 5, 0));
        offset.InsertKeyFrame(1, Vector3.Zero, ease);
        fade.InsertKeyFrame(0, .82f);
        fade.InsertKeyFrame(1, 1, ease);
        offset.Duration = fade.Duration = TimeSpan.FromMilliseconds(150);
        visual.StartAnimation("Translation", offset);
        visual.StartAnimation("Opacity", fade);
    }
}
