using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// The in-chat "执行计划" card. It is deliberately compact (two text rows)
    /// so it fits the 248px panel as a scrolling message instead of taking a
    /// fixed row away from the chat input. Every step is a selectable/visible
    /// TextBlock Run, so UIA and screenshots can both read the current state.
    /// </summary>
    internal sealed class AgentPlanCard : Border
    {
        private static readonly Brush HeaderBrush = Frozen(49, 92, 193);
        private static readonly Brush PendingBrush = Frozen(123, 143, 181);
        private static readonly Brush ActiveBrush = Frozen(52, 101, 215);
        private static readonly Brush DoneBrush = Frozen(44, 138, 91);
        private static readonly Brush FailedBrush = Frozen(163, 54, 33);
        private static readonly Brush SeparatorBrush = Frozen(160, 176, 204);

        private readonly TextBlock _header = new TextBlock();
        private readonly WrapPanel _stepsPanel = new WrapPanel();
        private AgentPlan _plan;

        internal AgentPlanCard()
        {
            Background = new SolidColorBrush(Color.FromRgb(244, 248, 255));
            BorderBrush = new SolidColorBrush(Color.FromRgb(201, 219, 250));
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(10);
            Padding = new Thickness(10, 6, 10, 7);
            Margin = new Thickness(0, 4, 16, 4);
            HorizontalAlignment = HorizontalAlignment.Left;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            var panel = new StackPanel();
            _header.TextWrapping = TextWrapping.Wrap;
            _header.FontSize = 11.5;
            _header.Margin = new Thickness(0, 0, 0, 2);
            _stepsPanel.Orientation = Orientation.Horizontal;
            panel.Children.Add(_header);
            panel.Children.Add(_stepsPanel);
            Child = panel;
            DisplayText = string.Empty;
        }

        internal AgentPlan Plan
        {
            get { return _plan; }
        }

        /// <summary>Plain text mirror of the visible card (useful for UI checks).</summary>
        internal string DisplayText { get; private set; }

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        internal void Bind(AgentPlan plan)
        {
            _plan = plan;
            Refresh();
        }

        internal void Refresh()
        {
            _header.Inlines.Clear();
            _stepsPanel.Children.Clear();
            if (_plan == null)
            {
                DisplayText = string.Empty;
                return;
            }

            _header.Inlines.Add(new Run(_plan.ProgressText)
            {
                FontWeight = FontWeights.SemiBold,
                Foreground = HeaderBrush
            });

            var lines = new List<string>();
            lines.Add(_plan.ProgressText);
            for (var i = 0; i < _plan.Steps.Count; i++)
            {
                var step = _plan.Steps[i];
                if (i > 0)
                {
                    _stepsPanel.Children.Add(new TextBlock
                    {
                        Text = "→",
                        Foreground = SeparatorBrush,
                        FontSize = 11,
                        Margin = new Thickness(4, 0, 4, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                Brush brush;
                FontWeight weight;
                switch (step.State)
                {
                    case PlanStepState.Active:
                        brush = ActiveBrush;
                        weight = FontWeights.SemiBold;
                        break;
                    case PlanStepState.Done:
                        brush = DoneBrush;
                        weight = FontWeights.Normal;
                        break;
                    case PlanStepState.Failed:
                        brush = FailedBrush;
                        weight = FontWeights.SemiBold;
                        break;
                    case PlanStepState.Skipped:
                        brush = PendingBrush;
                        weight = FontWeights.Normal;
                        break;
                    default:
                        brush = PendingBrush;
                        weight = FontWeights.Normal;
                        break;
                }

                // One TextBlock per step: a WrapPanel moves whole steps to the
                // next line and never splits a title mid-word in the narrow chat.
                _stepsPanel.Children.Add(new TextBlock
                {
                    Text = AgentPlan.Glyph(step.State) + " " + step.Title,
                    Foreground = brush,
                    FontWeight = weight,
                    FontSize = 11,
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalAlignment = VerticalAlignment.Center
                });
                lines.Add(AgentPlan.Glyph(step.State) + " " + step.Title);
            }

            DisplayText = string.Join("\n", lines.ToArray());
        }
    }
}
