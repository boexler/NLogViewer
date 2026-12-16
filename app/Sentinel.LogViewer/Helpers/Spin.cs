using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Sentinel.LogViewer.Helpers;

/// <summary>
/// Turns an element once each time the number that is bound to <c>Spin.On</c> goes up
/// </summary>
public static class Spin
{
	public static readonly DependencyProperty OnProperty =
		DependencyProperty.RegisterAttached("On", typeof(int), typeof(Spin), new PropertyMetadata(-1, OnChanged));

	private static readonly DependencyProperty TurningProperty =
		DependencyProperty.RegisterAttached("Turning", typeof(bool), typeof(Spin), new PropertyMetadata(false));

	public static int GetOn(DependencyObject element) => (int)element.GetValue(OnProperty);

	public static void SetOn(DependencyObject element, int value) => element.SetValue(OnProperty, value);

	private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		// The first value is the one that was there before the element was shown. Windows may have animations switched off.
		if (d is not UIElement element || (int)e.OldValue < 0 || (int)e.NewValue <= (int)e.OldValue
		    || !SystemParameters.ClientAreaAnimation || (bool)element.GetValue(TurningProperty))
			return;

		var rotation = new RotateTransform();
		element.RenderTransformOrigin = new Point(0.5, 0.5);
		element.RenderTransform = rotation;

		var turn = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.8)) { FillBehavior = FillBehavior.Stop };
		turn.Completed += (_, _) => element.SetValue(TurningProperty, false);
		element.SetValue(TurningProperty, true);
		rotation.BeginAnimation(RotateTransform.AngleProperty, turn);
	}
}
