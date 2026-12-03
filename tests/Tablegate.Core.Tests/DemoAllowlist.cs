using Tablegate.Core;

namespace Tablegate.Core.Tests;

/// <summary>The demo's allowlist, as the server's appsettings.json has it.</summary>
internal static class DemoAllowlist
{
    public static readonly Allowlist Instance = new("assistant",
    [
        new AllowedTable("customers", "People", ["customer_id", "name", "email", "phone", "town", "postcode_area", "club_member", "marketing_opt_in", "joined_on"],
            new Dictionary<string, string> { ["name"] = "first name and initial", ["email"] = "first letter and domain", ["phone"] = "last three digits hidden" }),
        new AllowedTable("orders", "Sales", ["order_id", "customer_id", "placed_at", "channel", "status", "total"], new Dictionary<string, string>()),
        new AllowedTable("order_lines", "Lines", ["order_id", "line_no", "part_id", "quantity", "unit_price", "line_total"], new Dictionary<string, string>()),
        new AllowedTable("parts", "Parts", ["part_id", "sku", "name", "category", "unit_price", "stock_qty", "supplier"], new Dictionary<string, string>()),
        new AllowedTable("repairs", "Repairs", ["repair_id", "customer_id", "bike", "job", "booked_in", "promised_for", "completed_on", "status", "mechanic_id", "labour_minutes", "quote"], new Dictionary<string, string>()),
        new AllowedTable("staff", "Staff", ["staff_id", "first_name", "role", "started_on"], new Dictionary<string, string>()),
    ]);

    public static QueryGuard Guard() => new(Instance);
}
