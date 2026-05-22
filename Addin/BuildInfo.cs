namespace ALADIN
{
    internal static class BuildInfo
    {
        public const string RevitYear =
#if REVIT2022
            "2022";
#elif REVIT2023
            "2023";
#elif REVIT2024
            "2024";
#elif REVIT2025
            "2025";
#else
            "unknown";
#endif
    }
}
