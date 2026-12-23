using System.Collections.Generic;
using System.Linq;

namespace NexaCoder.Core.Tools
{
    /// <summary>
    /// The folders outside the opened one that the user's requests are about, such as a second project to compare with. Searches
    /// look there too when they find nothing. "Look again" does not name them a second time, so they stay until a request names others.
    /// </summary>
    public sealed class OtherFolders
    {
        IReadOnlyList<string> _folders = new List<string>();

        public IReadOnlyList<string> List => _folders;

        public void Set(IEnumerable<string> folders)
        {
            var list = folders.ToList();
            if (list.Count > 0) _folders = list;
        }
    }
}
