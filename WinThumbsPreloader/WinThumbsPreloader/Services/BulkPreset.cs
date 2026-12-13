#nullable enable
using System.Collections.Generic;

namespace WinThumbsPreloader.Services
{
    public sealed class BulkPreset
    {
        public string Name { get; set; } = string.Empty;
        public List<string> Paths { get; set; } = new List<string>();
        public bool Recursive { get; set; } = true;
        public bool MultiThreaded { get; set; } = true;
        public int Threads { get; set; } = 0;
        public int MaximumInstances { get; set; } = 0;
        public string Method { get; set; } = "Sequentially";
    }
}
