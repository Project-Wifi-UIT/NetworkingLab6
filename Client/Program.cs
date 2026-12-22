namespace Clinic;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new Dashboard(args.FirstOrDefault() ?? "127.0.0.1"));
    }
}
