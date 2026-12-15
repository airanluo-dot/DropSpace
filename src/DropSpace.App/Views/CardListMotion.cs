using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace DropSpace.App.Views;

internal static class CardListMotion
{
    internal static void Reveal(UIElement list, bool reducedMotion) =>
        Reveal(list, reducedMotion, 5, .82f, 150);

    internal static void RevealPane(UIElement pane, bool reducedMotion) =>
        Reveal(pane, reducedMotion, 3, .92f, 132);

    private static void Reveal(UIElement element, bool reducedMotion, float distance, float opacity, int milliseconds)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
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
        offset.InsertKeyFrame(0, new Vector3(0, distance, 0));
        offset.InsertKeyFrame(1, Vector3.Zero, ease);
        fade.InsertKeyFrame(0, opacity);
        fade.InsertKeyFrame(1, 1, ease);
        offset.Duration = fade.Duration = TimeSpan.FromMilliseconds(milliseconds);
        visual.StartAnimation("Translation", offset);
        visual.StartAnimation("Opacity", fade);
    }
}
