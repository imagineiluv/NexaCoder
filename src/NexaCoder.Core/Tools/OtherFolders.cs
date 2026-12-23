using System;
using System.Collections.Generic;
using System.Linq;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Tools
{
    /// <summary>
    /// The folders outside the opened one that the user's requests are about, such as a second project to compare with: those the
    /// user opened by hand (/add-dir), and those a request named. Searches look there too when they find nothing.
    /// </summary>
    public sealed class OtherFolders
    {
        // Replaced, never changed: a search may be reading them.
        IReadOnlyList<string> _named = Array.Empty<string>();
        IReadOnlyList<string> _added = Array.Empty<string>();

        /// <summary>All of them; one that lies in another is part of that.</summary>
        public IReadOnlyList<string> List
        {
            get
            {
                var all = _named.Concat(_added).Distinct(PathUtil.Comparer).ToList();
                return all.Where(f => !all.Any(o => o.Length < f.Length && PathUtil.IsUnder(o, f))).ToList();
            }
        }

        /// <summary>Those the user opened with /add-dir: reading there is not asked about. They are saved with the session.</summary>
        public IReadOnlyList<string> Added => _added;

        /// <summary>The folders a request names. "Look again" does not name them a second time, so they stay until a request names others.</summary>
        public void Set(IEnumerable<string> folders)
        {
            var list = folders.ToList();
            if (list.Count > 0) _named = list;
        }

        /// <summary>Opens a folder; those inside it are part of it from then on. False when it is open already.</summary>
        public bool Add(string folder)
        {
            if (IsAdded(folder)) return false;
            _added = _added.Where(f => !PathUtil.IsUnder(folder, f)).Append(folder).ToList();
            return true;
        }

        public bool Remove(string folder)
        {
            var left = _added.Where(f => !f.Equals(folder, PathUtil.Comparison)).ToList();
            if (left.Count == _added.Count) return false;
            _added = left;
            _named = _named.Where(f => !PathUtil.IsUnder(folder, f)).ToList();
            return true;
        }

        /// <summary>Whether a file or folder is in one the user opened.</summary>
        public bool IsAdded(string fullPath) => _added.Any(f => PathUtil.IsUnder(f, fullPath));
    }
}
