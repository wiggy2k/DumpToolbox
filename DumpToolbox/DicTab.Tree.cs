using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text;
using Avalonia.Threading;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DumpToolbox.Core;

namespace DumpToolbox;

public partial class MainWindow
{
    private void BuildDicTree(SkeletonInspectionResult inspection)
    {
        _dicMatchedTreeRoots.Clear();
        _dicOutstandingTreeRoots.Clear();
        _dicNodes.Clear();

        bool IsReady(SkeletonContentEntry entry) => entry.CanRestore &&
            (_dicAppliedEntries.Contains(entry.Path) || _dicMatches.ContainsKey(entry.Path) ||
             entry.IsEmpty || !entry.RequiresSource);

        SkeletonContentEntry[] ready = inspection.Entries.Where(IsReady).ToArray();
        SkeletonContentEntry[] outstanding = inspection.Entries.Where(entry => !IsReady(entry)).ToArray();
        BuildDicTreeGroup(_dicMatchedTreeRoots, ready);
        BuildDicTreeGroup(_dicOutstandingTreeRoots, outstanding);
        int needed = outstanding.Count(IsRequiredDicSourceEntry);
        DicMatchedTreeHeading.Text = $"Have / ready — {ready.Length:N0}";
        DicOutstandingTreeHeading.Text = $"Need / unknown — {needed:N0} needed, {outstanding.Length - needed:N0} unknown";
    }

    private void BuildDicTreeGroup(
        ObservableCollection<SkeletonTreeNode> roots,
        IReadOnlyList<SkeletonContentEntry> entries)
    {
        var folders = new Dictionary<string, SkeletonTreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (SkeletonContentEntry entry in entries.Where(entry => !entry.IsSpecial))
        {
            string[] parts = entry.Path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            ObservableCollection<SkeletonTreeNode> children = roots;
            string accumulated = string.Empty;
            foreach (string part in parts[..^1])
            {
                accumulated += "/" + part;
                if (!folders.TryGetValue(accumulated, out SkeletonTreeNode? folder))
                {
                    folder = new SkeletonTreeNode(part);
                    folders.Add(accumulated, folder);
                    children.Add(folder);
                }
                children = folder.Children;
            }
            var node = new SkeletonTreeNode(parts[^1], entry);
            SetDicNodeStatus(node, entry);
            children.Add(node);
            _dicNodes[entry.Path] = node;
        }
        SortSkeletonTreeNodes(roots);
        SkeletonContentEntry[] special = entries.Where(entry => entry.IsSpecial).ToArray();
        if (special.Length == 0)
            return;
        var specialRoot = new SkeletonTreeNode("[Special / metadata entries]");
        foreach (SkeletonContentEntry entry in special)
        {
            var node = new SkeletonTreeNode(entry.Path.Trim('/'), entry);
            SetDicNodeStatus(node, entry);
            specialRoot.Children.Add(node);
            _dicNodes[entry.Path] = node;
        }
        SortSkeletonTreeNodes(specialRoot.Children);
        roots.Add(specialRoot);
    }

    private void SetDicNodeStatus(SkeletonTreeNode node, SkeletonContentEntry entry)
    {
        node.SourcePath = null;
        if (_dicAppliedEntries.Contains(entry.Path))
        {
            node.Status = "✓ RESTORED";
            node.SourcePath = _dicState?.LastOutputPath;
        }
        else if (_dicMatches.TryGetValue(entry.Path, out SkeletonSourceMatch? match))
        {
            node.Status = "✓ MATCH";
            node.SourcePath = match.SourcePath;
        }
        else if (!entry.CanRestore)
            node.Status = "? UNAVAILABLE";
        else if (entry.IsEmpty)
            node.Status = "✓ EMPTY";
        else if (!entry.RequiresSource)
            node.Status = "✓ PRESERVED";
        else
            node.Status = "✗ STILL NEEDED";
    }

    private void ResetDicMatchStatuses() => MarkDicMissingStatuses();

    private void MarkDicMissingStatuses()
    {
        if (_dicInspection is not null)
            BuildDicTree(_dicInspection);
    }

    private static bool IsRequiredDicSourceEntry(SkeletonContentEntry entry)
    {
        if (!entry.CanRestore || entry.IsEmpty)
            return false;
        if (entry.SpecialKind == SkeletonSpecialKind.SystemArea &&
            string.Equals(entry.Sha1, SkeletonResurrectionService.ZeroSystemAreaSha1, StringComparison.OrdinalIgnoreCase))
            return false;
        return entry.RequiresSource;
    }

    private void SetDicRunning(bool running)
    {
        DicCancelButton.IsEnabled = running;
        DicLogBrowseButton.IsEnabled = !running;
        DicSourceBrowseButton.IsEnabled = !running;
        DicDonorBrowseButton.IsEnabled = !running;
        DicCompanionStampBrowseButton.IsEnabled = !running;
        DicOutputBrowseButton.IsEnabled = !running;
        DicLoadButton.IsEnabled = !running;
        DicAllowMissingCheckBox.IsEnabled = !running;
        DicForceRehashCheckBox.IsEnabled = !running;
        DicForceMatchedJolietNamesCheckBox.IsEnabled = !running;
        DicVerboseLoggingCheckBox.IsEnabled = !running;
        DicLogPathBox.IsReadOnly = running;
        DicSourceFolderBox.IsReadOnly = running;
        DicDonorImageBox.IsReadOnly = running;
        DicCompanionStampBox.IsReadOnly = running;
        DicOutputBox.IsReadOnly = running;

        if (running)
        {
            DicMatchButton.IsEnabled = false;
            DicDonorScanButton.IsEnabled = false;
            DicResurrectButton.IsEnabled = false;
            DicClearStateButton.IsEnabled = false;
        }
    }

    private void UpdateDicActionButtons()
    {
        bool loaded = _dicInspection is not null && _dicCts is null;
        bool donorRequirementsRequired = _dicInspection?.DonorRequirements?.Any(requirement => requirement.BlocksResurrection) == true;
        DicMatchButton.IsEnabled = loaded;
        DicDonorScanButton.IsEnabled = loaded;
        bool duplicateSourcesAvailable = loaded && _dicInspection is { } inspection &&
            DicDuplicateRecordSourceRecoveryService.CanAttempt(inspection, _dicMatches, DicSourceFolderBox.Text?.Trim() ?? "");
        DicResurrectButton.IsEnabled = loaded && (!donorRequirementsRequired || _dicDonorRequirementsSatisfied || duplicateSourcesAvailable);
        DicClearStateButton.IsEnabled = loaded && !string.IsNullOrWhiteSpace(_dicStatePath);
    }

}
