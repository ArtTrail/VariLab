using System.Collections.Generic;

namespace VariLab.Models;

/// <summary>One labeled, colored line for <c>MultiSeriesPlotControl</c>.</summary>
public record PlotSeries(string Label, string Color, IReadOnlyList<PlotPoint> Points);
