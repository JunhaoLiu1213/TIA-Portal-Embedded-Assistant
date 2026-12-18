using System;
using System.Threading;

namespace TiaAssistant.AddIn
{
    internal sealed class ProjectSession
    {
        private string _scope;
        private CancellationTokenSource _source = new CancellationTokenSource();
        internal CancellationToken Token => _source.Token;
        internal static readonly AsyncLocal<CancellationToken> Active = new AsyncLocal<CancellationToken>();

        internal static readonly AsyncLocal<string> Expected = new AsyncLocal<string>();
        internal bool Bound => _scope != null;
        internal bool IsCurrent(string key) => !string.IsNullOrWhiteSpace(key) && _scope == "file:" + key;

        internal bool Select(string key, string name)
        {
            var next = !string.IsNullOrWhiteSpace(key) ? "file:" + key :
                string.IsNullOrWhiteSpace(name) ? null : "name:" + name;
            if (string.Equals(next, _scope, StringComparison.Ordinal)) return false;
            _scope = next;
            Renew();
            return true;
        }

        internal void Renew()
        {
            var previous = _source;
            _source = new CancellationTokenSource();
            previous.Cancel();
        }
    }
}
