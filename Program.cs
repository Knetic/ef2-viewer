namespace Ef2Viewer;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--verify")
            return Verify.Run(args.Skip(1).FirstOrDefault() ?? Paks.FindInstallation());
        ApplicationConfiguration.Initialize();
        Application.Run(new MainWindow(args.FirstOrDefault() ?? Paks.FindInstallation()));
        return 0;
    }
}
