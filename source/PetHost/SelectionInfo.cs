namespace TiaAssistant.AddIn
{
    public sealed class SelectionInfo
    {
        public static readonly SelectionInfo Empty = new SelectionInfo();

        public string Label { get; set; }

        public string Type { get; set; }

        public string Path { get; set; }

        public string ProjectKey { get; set; }

        public string Project { get; set; }
    }
}
