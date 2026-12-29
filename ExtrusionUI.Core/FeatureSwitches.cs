namespace ExtrusionUI.Core
{
    /// <summary>
    /// Startup-only feature switches (set by the bootstrapper from command-line args before any service is resolved).
    /// Old paths stay reachable behind these; the defaults are the current product behaviour.
    ///
    ///   --traverse-settings   bring back the Settings "Traverse" tab and its serial Get/Set commands
    ///                         (TraverseHomeOffset, SpoolWidth, TraverseLeadWidth, TraverseRPM, TraverseLeadRPM,
    ///                         TraverseStartPosition, TraverseMotionStatus). Off by default: the traverse on this
    ///                         machine cannot be set from this software.
    /// </summary>
    public static class FeatureSwitches
    {
        public static bool TraverseSettings { get; set; }
    }
}
