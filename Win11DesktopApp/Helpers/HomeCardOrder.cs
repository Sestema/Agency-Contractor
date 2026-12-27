using System;
using System.Collections.Generic;

namespace Win11DesktopApp.Helpers
{
    /// <summary>The order of the tiles on the home page, one for the folders and the server.</summary>
    public static class HomeCardOrder
    {
        /// <summary>The only tile that is there with the server and not with a folder.</summary>
        public const string Tasks = "tasks";

        /// <summary>When the tiles are moved while the tasks are not there, their place must not be forgotten.</summary>
        public static List<string> Keep(List<string>? before, List<string> now)
        {
            if (before?.IndexOf(Tasks) is >= 0 and var place && !now.Contains(Tasks))
                now.Insert(Math.Min(place, now.Count), Tasks);
            return now;
        }
    }
}
