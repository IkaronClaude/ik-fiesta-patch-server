using System.Windows.Forms;
using Fiesta.PatchClient;

namespace FiestaPatcher;

// Example WinForms patcher built on the Fiesta.PatchClient library. Drop the
// exe + patcher.config (PatchUrl=...) into the client folder and run it; it
// patches its own directory. Intentionally small -- it's a reference UI, not a
// product. The real work is all in Fiesta.PatchClient.PatchClient.
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        CleanupOldExe(); // delete the previous exe left by a self-update
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }

    // After a self-update the patcher relaunches, and the old exe (renamed to
    // ".old" by the patch client) is no longer running -- delete it now.
    private static void CleanupOldExe()
    {
        string? exe = Environment.ProcessPath;
        if (exe is null) return;
        try
        {
            foreach (string old in Directory.EnumerateFiles(
                         Path.GetDirectoryName(exe)!, Path.GetFileName(exe) + ".old*"))
            {
                try { File.Delete(old); } catch { /* still locked; a later launch gets it */ }
            }
        }
        catch { /* best effort */ }
    }
}

internal sealed class MainForm : Form
{
    private readonly ProgressBar _bar;
    private readonly TextBox _log;
    private readonly Button _update;
    private readonly Button _repair;
    private readonly Button _repairFull;

    public MainForm()
    {
        Text = "Fiesta Client Patcher";
        Width = 560;
        Height = 360;
        MinimumSize = new System.Drawing.Size(420, 260);

        _bar = new ProgressBar { Dock = DockStyle.Top, Height = 22, Style = ProgressBarStyle.Continuous };
        _log = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, Font = new System.Drawing.Font("Consolas", 9f),
        };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6),
        };
        _update = new Button { Text = "Update", Width = 100, Height = 30 };
        _repair = new Button { Text = "Repair", Width = 100, Height = 30 };
        _repairFull = new Button { Text = "Repair (Full)", Width = 110, Height = 30 };
        _update.Click += async (_, _) => await RunAsync(RepairMode.None);
        _repair.Click += async (_, _) => await RunAsync(RepairMode.Light);
        _repairFull.Click += async (_, _) => await RunAsync(RepairMode.Full);
        buttons.Controls.Add(_update);
        buttons.Controls.Add(_repair);
        buttons.Controls.Add(_repairFull);

        Controls.Add(_log);
        Controls.Add(buttons);
        Controls.Add(_bar);
    }

    private async Task RunAsync(RepairMode mode)
    {
        _update.Enabled = _repair.Enabled = _repairFull.Enabled = false;
        _bar.Style = ProgressBarStyle.Marquee;
        try
        {
            string exeDir = AppContext.BaseDirectory;
            string configPath = Path.Combine(exeDir, "patcher.config");
            string? baseUrl = ReadPatchUrl(configPath);
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                Append($"ERROR: set PatchUrl=... in {configPath}");
                return;
            }

            Append(mode switch
            {
                RepairMode.Full => "Full repair — re-downloading the client...",
                RepairMode.Light => "Repair — re-applying recent patches...",
                _ => "Checking for updates...",
            });
            Append($"  Server: {baseUrl}");
            Append($"  Folder: {exeDir}");

            var progress = new Progress<PatchProgress>(p =>
            {
                Append("  " + p.Message);
                if (p.Phase == "patch" && p.Total > 0)
                {
                    _bar.Style = ProgressBarStyle.Continuous;
                    _bar.Maximum = (int)p.Total;
                    _bar.Value = Math.Min((int)p.Current, _bar.Maximum);
                }
            });

            var client = new PatchClient();
            PatchResult result = await client.UpdateAsync(
                new PatchClientOptions { BaseUrl = baseUrl, ClientDir = exeDir, Repair = mode },
                progress);

            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = _bar.Maximum;
            Append(result.Outcome == PatchOutcome.Failed ? $"FAILED: {result.Message}" : result.Message);

            if (result.SelfUpdated)
            {
                Append("Patcher updated itself -- restarting...");
                if (Environment.ProcessPath is { } exe)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
                Application.Exit();
                return;
            }
        }
        catch (Exception ex)
        {
            Append("ERROR: " + ex.Message);
        }
        finally
        {
            _bar.Style = ProgressBarStyle.Continuous;
            _update.Enabled = _repair.Enabled = _repairFull.Enabled = true;
        }
    }

    private static string? ReadPatchUrl(string configPath)
    {
        if (!File.Exists(configPath)) return null;
        foreach (string line in File.ReadAllLines(configPath))
        {
            string t = line.Trim();
            if (t.StartsWith("PatchUrl=", StringComparison.OrdinalIgnoreCase))
                return t["PatchUrl=".Length..].Trim();
        }
        return null;
    }

    private void Append(string line)
    {
        _log.AppendText(line + Environment.NewLine);
    }
}
