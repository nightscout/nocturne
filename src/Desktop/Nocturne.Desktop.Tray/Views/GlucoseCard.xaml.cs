using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nocturne.Desktop.Tray.Helpers;
using Nocturne.Core.Models.Widget;
using Nocturne.Desktop.Tray.Extensions;
using Nocturne.Desktop.Tray.Models;
using Nocturne.Widget.Contracts;
using DirectionHelper = Nocturne.Widget.Contracts.Helpers.DirectionHelper;
using GlucoseFormatHelper = Nocturne.Widget.Contracts.Helpers.GlucoseFormatHelper;
using GlucoseUnit = Nocturne.Widget.Contracts.GlucoseUnit;
using TimeAgoHelper = Nocturne.Widget.Contracts.Helpers.TimeAgoHelper;
using Windows.UI;

namespace Nocturne.Desktop.Tray.Views;

public sealed partial class GlucoseCard : UserControl
{
    public GlucoseCard()
    {
        this.InitializeComponent();
    }

    public void Update(V4GlucoseReading? reading, TraySettings settings)
    {
        if (reading is null)
        {
            BgValueText.Text = "---";
            BgValueText.Foreground = new SolidColorBrush(GlucoseRangeHelper.StaleColor);
            TrendArrowText.Text = "";
            DeltaText.Text = "";
            TimeAgoText.Text = "No data";
            RangeLabelText.Text = "";
            UnitText.Text = settings.Unit == GlucoseUnit.MmolL ? "mmol/L" : "mg/dL";
            return;
        }

        var color = GlucoseRangeHelper.GetColor(
            reading.Sgv,
            settings.UrgentLowThreshold,
            settings.LowThreshold,
            settings.HighThreshold,
            settings.UrgentHighThreshold);

        var brush = new SolidColorBrush(color);

        BgValueText.Text = GlucoseFormatHelper.FormatReading(reading, settings.Unit);
        BgValueText.Foreground = brush;

        var isStale = TimeAgoHelper.IsStale(reading.GetTimestamp());
        var direction = DirectionHelper.ShownDirection(reading, isStale);
        var rotation = DirectionHelper.GetFluentRotation(direction);
        TrendArrowText.Text = direction is null
            ? ""
            : rotation is null
            ? DirectionHelper.GetFluentGlyph(direction)
            : DirectionHelper.FluentArrowUpGlyph;
        TrendArrowText.Foreground = brush;
        TrendArrowRotation.Angle = rotation ?? 0;

        var delta = GlucoseRangeHelper.FormatDelta(DirectionHelper.ShownDelta(reading, isStale), settings.Unit);
        DeltaText.Text = delta;
        UnitText.Text = GlucoseFormatHelper.FormatReadingUnit(reading, settings.Unit);

        TimeAgoText.Text = TimeAgoHelper.Format(reading.GetTimestamp());

        if (isStale)
        {
            BgValueText.Opacity = 0.5;
            TimeAgoText.Text += " (stale)";
        }
        else
        {
            BgValueText.Opacity = 1.0;
        }

        RangeLabelText.Text = GlucoseRangeHelper.GetRangeLabel(
            reading.Sgv,
            settings.UrgentLowThreshold,
            settings.LowThreshold,
            settings.HighThreshold,
            settings.UrgentHighThreshold);
        RangeLabelText.Foreground = brush;
    }
}
