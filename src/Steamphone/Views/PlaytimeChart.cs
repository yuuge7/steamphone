using System.Windows.Input;
using Microsoft.Maui.Controls.Shapes;
using Steamphone.ViewModels;

namespace Steamphone.Views;

/// <summary>
/// Native column chart with one series. Each column is a labelled button, so touch, keyboard and TalkBack users
/// can select it. The selected value also appears as normal text below the chart.
/// </summary>
public sealed class PlaytimeChart : Grid
{
    private const double PlotHeight = 120;
    private const double MaximumBarWidth = 24;
    public static readonly BindableProperty BarsProperty = BindableProperty.Create(nameof(Bars),
        typeof(IReadOnlyList<PeriodBar>), typeof(PlaytimeChart), propertyChanged: (view, _, _) => ((PlaytimeChart)view).Build());
    public static readonly BindableProperty SelectedBarProperty = BindableProperty.Create(nameof(SelectedBar),
        typeof(PeriodBar), typeof(PlaytimeChart), propertyChanged: (view, _, _) => ((PlaytimeChart)view).ShowSelection());
    public static readonly BindableProperty SelectCommandProperty = BindableProperty.Create(nameof(SelectCommand),
        typeof(ICommand), typeof(PlaytimeChart));
    private readonly List<(PeriodBar Bar, Border Column, Label Axis, Button Button)> columns = [];

    public IReadOnlyList<PeriodBar>? Bars { get => (IReadOnlyList<PeriodBar>?)GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public PeriodBar? SelectedBar { get => (PeriodBar?)GetValue(SelectedBarProperty); set => SetValue(SelectedBarProperty, value); }
    public ICommand? SelectCommand { get => (ICommand?)GetValue(SelectCommandProperty); set => SetValue(SelectCommandProperty, value); }

    public PlaytimeChart()
    {
        // The value labels sit above the plot, so the longest bar still leaves room for its own label.
        RowDefinitions = [new(20), new(PlotHeight), new(1), new(24)];
        ColumnSpacing = 2;
    }

    private void Build()
    {
        Children.Clear();
        ColumnDefinitions.Clear();
        columns.Clear();
        if (Bars is not { Count: > 0 } bars) return;
        var baseline = new BoxView { HeightRequest = 1 };
        baseline.SetAppThemeColor(BoxView.ColorProperty, Color.FromArgb("#C2D0DC"), Color.FromArgb("#425568"));
        for (var i = 0; i < bars.Count; i++)
        {
            ColumnDefinitions.Add(new(GridLength.Star));
            var bar = bars[i];
            var height = bar.DurationTicks == 0 ? 0 : Math.Max(4, PlotHeight * bar.Fraction);
            var column = new Border
            {
                StrokeThickness = 0, StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(4, 4, 0, 0) },
                HeightRequest = height, MaximumWidthRequest = MaximumBarWidth, WidthRequest = MaximumBarWidth,
                HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.End, IsVisible = height > 0
            };
            // Chart labels keep their size so columns stay aligned. The text below follows the user's font size.
            var value = ChartLabel(bar.ValueLabel);
            value.VerticalOptions = LayoutOptions.End;
            value.TranslationY = PlotHeight - height;
            var axis = ChartLabel(bar.AxisLabel);
            axis.VerticalOptions = LayoutOptions.End;
            var button = new Button
            {
                Style = null, BackgroundColor = Colors.Transparent, BorderWidth = 0, Padding = 0, CornerRadius = 8,
                Command = new Command(() => SelectCommand?.Execute(bar))
            };
            SemanticProperties.SetDescription(button, bar.Description);
            AutomationProperties.SetIsInAccessibleTree(value, false);
            AutomationProperties.SetIsInAccessibleTree(axis, false);
            this.Add(column, i, 1);
            this.Add(value, i, 0);
            this.Add(axis, i, 3);
            this.Add(button, i, 0);
            SetRowSpan((BindableObject)button, 4);
            columns.Add((bar, column, axis, button));
        }
        this.Add(baseline, 0, 2);
        SetColumnSpan((BindableObject)baseline, bars.Count);
        ShowSelection();
    }

    private static Label ChartLabel(string text)
    {
        var label = new Label
        {
            Text = text, FontSize = 11, FontAutoScalingEnabled = false, HorizontalTextAlignment = TextAlignment.Center,
            MaxLines = 1, LineBreakMode = LineBreakMode.NoWrap
        };
        label.SetAppThemeColor(Label.TextColorProperty, Color.FromArgb("#536779"), Color.FromArgb("#A1B2C2"));
        return label;
    }

    private void ShowSelection()
    {
        foreach (var (bar, column, axis, button) in columns)
        {
            var selected = ReferenceEquals(bar, SelectedBar);
            // One hue: full strength for the selection and a quieter step for the rest.
            column.SetAppThemeColor(BackgroundColorProperty, Color.FromArgb(selected ? "#166D91" : "#8DB8CB"),
                Color.FromArgb(selected ? "#73C7E8" : "#3F6F88"));
            axis.FontFamily = selected ? "BarlowSemiBold" : "Barlow";
            axis.SetAppThemeColor(Label.TextColorProperty, Color.FromArgb(selected ? "#162637" : "#536779"),
                Color.FromArgb(selected ? "#EFF4F8" : "#A1B2C2"));
            SemanticProperties.SetHint(button, selected ? Steamphone.Core.Localization.AppText.Current["Stats_Selected"] : "");
        }
    }
}
