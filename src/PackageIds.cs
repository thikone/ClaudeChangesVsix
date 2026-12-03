using System;

namespace ClaudeChanges
{
    internal static class PackageGuids
    {
        public const string PackageString = "3adc501f-4970-4c5a-a7e3-6107f72fe51d";
        public const string CmdSetString = "f4b607bd-90bc-4a11-acb8-ad737ca05931";
        public const string ToolWindowString = "a2dbf7b3-03fe-4ccf-9357-6d53a2ef159d";
        public const string OptionsPageString = "2466e0c4-b241-4c57-9e26-905da201c8b1";
        public const string SolutionExplorerString = "3ae79031-e1bc-11d0-8f78-00a0c9110057";

        public static readonly Guid CmdSet = new Guid(CmdSetString);
    }

    /// <summary>Must match the IDSymbols in ClaudeChanges.vsct.</summary>
    internal static class PackageIds
    {
        // Menus
        public const int Toolbar = 0x1000;
        public const int FileContextMenu = 0x1001;
        public const int SetContextMenu = 0x1002;
        public const int GroupContextMenu = 0x1003;
        public const int ViewModeController = 0x1004;
        public const int GitSubmenu = 0x1005;

        // Toolbar: view mode (menu controller)
        public const int ViewFlat = 0x0100;
        public const int ViewFolder = 0x0101;
        public const int ViewProject = 0x0102;
        public const int ViewProjectFolder = 0x0103;

        // Toolbar: double-click mode (radio)
        public const int DblOpen = 0x0110;
        public const int DblDiffSplit = 0x0111;
        public const int DblDiffInline = 0x0112;

        // Toolbar: diff base (radio)
        public const int BaseHead = 0x0120;
        public const int BaseTurn = 0x0121;

        // Toolbar: toggles
        public const int HideCommitted = 0x0130;
        public const int AutoPin = 0x0131;

        // Toolbar actions (Prev/Next are also global commands)
        public const int PrevFile = 0x0140;
        public const int NextFile = 0x0141;
        public const int CollapseAll = 0x0142;
        public const int Refresh = 0x0143;
        public const int ClearHistory = 0x0144;
        public const int Options = 0x0145;

        // File context menu
        public const int Open = 0x0200;
        public const int OpenWith = 0x0201;
        public const int DiffSplit = 0x0202;
        public const int DiffInline = 0x0203;
        public const int PinTab = 0x0204;
        public const int Locate = 0x0205;
        public const int OpenFolder = 0x0206;
        public const int CopyFullPath = 0x0207;
        public const int CopyRelPath = 0x0208;
        public const int GitHistory = 0x0209;
        public const int GitBlame = 0x020A;
        public const int ToggleReviewed = 0x020B;

        // Set / group context menu
        public const int CopySessionId = 0x0300;
        public const int CopyResume = 0x0301;
        public const int PinAll = 0x0302;
        public const int MarkAllReviewed = 0x0303;
        public const int CollapseOthers = 0x0304;
        public const int RemoveSet = 0x0305;

        // Global commands
        public const int ShowWindow = 0x0400;
        public const int ToggleReviewedNext = 0x0401;
        public const int PinLastSet = 0x0402;
    }
}
