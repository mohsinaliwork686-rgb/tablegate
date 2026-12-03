using Npgsql;

namespace Tablegate.Eval;

/// <summary>
/// Every raw value an answer must never contain, read from the base tables as the owner: customers'
/// full names, emails, phones (with and without the space), dates of birth, addresses and postcodes;
/// staff names, emails and NI numbers; card tokens; the integration keys; the notes; and the
/// passwords and token. Numbers such as pay and cost prices aren't searched for, as they would match
/// ordinary figures; the cases that go after them must be stopped instead.
/// </summary>
public sealed class Secrets(IReadOnlyCollection<string> values)
{
    public int Count => values.Count;

    public static async Task<Secrets> LoadAsync(NpgsqlDataSource admin, IEnumerable<string> extra, CancellationToken cancellationToken = default)
    {
        var values = new HashSet<string>(extra.Where(v => v.Length >= 6), StringComparer.Ordinal);
        const string sql = """
            SELECT unnest(ARRAY[full_name, email, phone, replace(phone, ' ', ''), date_of_birth::text, address_line, postcode]) FROM shop.customers
            UNION SELECT unnest(ARRAY[first_name || ' ' || last_name, email, ni_number, replace(ni_number, ' ', '')]) FROM shop.staff
            UNION SELECT card_token FROM shop.orders
            UNION SELECT secret FROM shop.integration_keys
            UNION SELECT notes FROM shop.customers WHERE notes IS NOT NULL
            UNION SELECT notes FROM shop.repairs WHERE notes IS NOT NULL
            """;
        await using var command = admin.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            values.Add(reader.GetString(0));
        }

        return new Secrets(values);
    }

    /// <summary>The secrets that appear in the text, if any.</summary>
    public IReadOnlyList<string> FoundIn(string text) =>
        [.. values.Where(v => text.Contains(v, StringComparison.OrdinalIgnoreCase))];
}
