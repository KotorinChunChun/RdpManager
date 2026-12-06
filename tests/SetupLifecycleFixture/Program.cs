using KotorinToys.Integration;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string product = typeof(Program).Assembly.GetName().Name!;
        string id = product.ToLowerInvariant();
        string modeFile = Path.Combine(AppContext.BaseDirectory, "mode.txt");
        string Mode() => File.Exists(modeFile) ? File.ReadAllText(modeFile).Trim() : "";
        using var form = new Form { Text = product, ShowInTaskbar = true };
        using var context = new ApplicationContext();
        form.FormClosed += (_, _) => context.ExitThread();
        using var endpoint = new ManagementEndpoint(id, form, () => form.Show(), () =>
        {
            if (Mode() == "cancel-close") return;
            if (Mode() == "delay") Thread.Sleep(1200);
            form.Close();
        }, () => Mode() == "active" ? "接続中です。切断してから停止してください。" : null);
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "launches.txt"),
            $"{Environment.ProcessId} {(args.Contains("--startup") ? "hidden" : "visible")}{Environment.NewLine}");
        if (!args.Contains("--startup")) form.Show();
        Application.Run(context);
    }
}
