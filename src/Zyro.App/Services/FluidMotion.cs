using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Zyro.App.Services;

public static class FluidMotion
{
    private static readonly BackEase SpringOut = new()
    {
        EasingMode = EasingMode.EaseOut,
        Amplitude = 0.22
    };

    private static readonly CubicEase SmoothOut = new()
    {
        EasingMode = EasingMode.EaseOut
    };

    public static void AnimateEntrance(UIElement element, double fromOffsetY = 20, int delayMs = 0, int durationMs = 460)
    {
        (ScaleTransform scale, TranslateTransform translate) = EnsureTransforms(element);

        element.Opacity = 0;
        translate.Y = fromOffsetY;
        scale.ScaleX = 0.965;
        scale.ScaleY = 0.965;

        var begin = TimeSpan.FromMilliseconds(delayMs);
        var duration = TimeSpan.FromMilliseconds(durationMs);

        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration)
        {
            BeginTime = begin,
            EasingFunction = SmoothOut
        });

        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromOffsetY, 0, duration)
        {
            BeginTime = begin,
            EasingFunction = SpringOut
        });

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.965, 1.0, duration)
        {
            BeginTime = begin,
            EasingFunction = SpringOut
        });

        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.965, 1.0, duration)
        {
            BeginTime = begin,
            EasingFunction = SpringOut
        });
    }

    public static void AnimatePulse(UIElement element, double peakScale = 1.035, int durationMs = 240)
    {
        (ScaleTransform scale, _) = EnsureTransforms(element);

        var anim = new DoubleAnimation(1.0, peakScale, TimeSpan.FromMilliseconds(durationMs / 2.0))
        {
            AutoReverse = true,
            EasingFunction = SmoothOut
        };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    public static void AnimateSmoothDouble(DependencyObject target, DependencyProperty property, double toValue, int durationMs = 220)
    {
        var anim = new DoubleAnimation
        {
            To = toValue,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = SmoothOut
        };
        if (target is IAnimatable animatable)
        {
            animatable.BeginAnimation(property, anim);
        }
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureTransforms(UIElement element)
    {
        element.RenderTransformOrigin = new Point(0.5, 0.5);

        if (element.RenderTransform is TransformGroup group &&
            group.Children.Count >= 2 &&
            group.Children[0] is ScaleTransform existingScale &&
            group.Children[1] is TranslateTransform existingTranslate)
        {
            return (existingScale, existingTranslate);
        }

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0, 0);
        var newGroup = new TransformGroup();
        newGroup.Children.Add(scale);
        newGroup.Children.Add(translate);
        element.RenderTransform = newGroup;
        return (scale, translate);
    }
}