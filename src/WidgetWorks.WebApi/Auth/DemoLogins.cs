namespace WidgetWorks.WebApi.Auth;

/// <summary>The addresses of the sign-ins the demo publishes, as configured for the seeder.</summary>
internal static class DemoLogins
{
    public static string?[] Emails(IConfiguration config)
        => [config["Seed:DemoAdminEmail"], config["Seed:DemoManagerEmail"], config["Seed:DemoCustomerEmail"]];
}
