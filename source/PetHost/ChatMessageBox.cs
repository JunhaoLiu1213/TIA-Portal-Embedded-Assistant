using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// Rich chat bubble: a read-only RichTextBox that turns the tiny Markdown
    /// subset into runs (real bold, monospace inline/fenced code). It stays
    /// selectable so the user can still copy answers out of the chat.
    /// </summary>
    internal sealed class ChatMessageBox : RichTextBox
    {
        internal string RawText { get; private set; }
        internal int DisplayLength { get; private set; }

        /// <summary>Raw text of the current bubble; handy for UI checks and tests.</summary>
        public string Text { get { return RawText ?? string.Empty; } }

        internal ChatMessageBox()
        {
            IsReadOnly = true;
            IsReadOnlyCaretVisible = false;
            IsUndoEnabled = false;
            IsDocumentEnabled = false;
            IsTabStop = false;
            BorderThickness = new Thickness(0);
            Background = Brushes.Transparent;
            Padding = new Thickness(0);
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            FontSize = 13.5;
        }

        internal void SetMarkdown(string raw)
        {
            RawText = raw ?? string.Empty;
            DisplayLength = RawText.Length;
            var doc = new FlowDocument
            {
                PagePadding = new Thickness(0),
                ColumnWidth = double.PositiveInfinity,
                LineHeight = 21,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight
            };
            var paragraph = new Paragraph { Margin = new Thickness(0) };
            var spans = ChatText.Parse(RawText);
            for (var i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                var run = new Run(span.Text);
                if (span.Bold) run.FontWeight = FontWeights.Bold;
                if (span.Code) run.FontFamily = new FontFamily("Consolas");
                paragraph.Inlines.Add(run);
            }
            doc.Blocks.Add(paragraph);
            Document = doc;
        }
    }
}
