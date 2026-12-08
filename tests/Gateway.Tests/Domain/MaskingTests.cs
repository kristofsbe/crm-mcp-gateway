using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using Gateway.Domain;

namespace Gateway.Tests.Domain;

public class MaskingTests
{
    private static readonly Caller Agent = new("a", "Agent", new HashSet<string> { Roles.CasesRead });
    private static readonly Caller Lead = new("l", "Lead", new HashSet<string> { Roles.CasesRead, Roles.ContactsUnmask });

    [Theory]
    [InlineData("+32 471 23 45 67", "+32 4•• •• •• 67")]
    [InlineData("0472 55 12 90", "04•• •• •• 90")]
    [InlineData("0472/55.12.90", "04••/••.••.90")]
    [InlineData("+32 9 233 45 67", "+32 9 ••• •• 67")]
    public void Phone_keeps_prefix_and_last_two_digits(string phone, string expected) =>
        Assert.Equal(expected, Masking.Phone(phone));

    [Fact]
    public void Email_keeps_first_letters_and_tld() =>
        Assert.Equal("j•••@e•••.com", Masking.Email("jan.janssens@example.com"));

    [Fact]
    public void Iban_keeps_country_and_last_four() =>
        Assert.Equal("BE•• •••• •••• 7034", Masking.Iban("BE68 5390 0754 7034"));

    [Fact]
    public void Free_text_is_masked_but_dates_amounts_and_case_numbers_stay()
    {
        var text = "Bel 0472 55 12 90 of mail jan@example.com. Terugbetaling op BE68 5390 0754 7034, "
                 + "adres Kerkstraat 12 bus 3. Bezoek 28/11/2026 10:00, kost € 450,00, zaak CAS-01042, 00001042.";
        var masked = Masking.Text(text);
        Assert.Equal("Bel 04•• •• •• 90 of mail j•••@e•••.com. Terugbetaling op BE•• •••• •••• 7034, "
                   + "adres [address masked]. Bezoek 28/11/2026 10:00, kost € 450,00, zaak CAS-01042, 00001042.", masked);
    }

    [Theory]
    [InlineData("28/11/2026 10:00", "28/11/2026 10:00")]
    [InlineData("2026-11-28 0472 55 12 90", "2026-11-28 04•• •• •• 90")]
    [InlineData("Op 28/11/2026 0472551290 bellen", "Op 28/11/2026 04••••••90 bellen")]
    public void Dates_are_kept_even_when_a_phone_follows(string text, string expected) =>
        Assert.Equal(expected, Masking.Text(text));

    [Theory]
    [InlineData("Rendez-vous rue de la Station 12 à Namur", "Rendez-vous [address masked] à Namur")]
    [InlineData("Passage chaussée de Bruxelles 245b demain", "Passage [address masked] demain")]
    [InlineData("Moved to 14 Baker Street last year", "Moved to [address masked] last year")]
    [InlineData("Nieuw adres: Sint-Pietersnieuwstraat 5", "Nieuw adres: [address masked]")]
    public void Street_addresses_are_masked(string text, string expected) => Assert.Equal(expected, Masking.Text(text));

    [Theory]
    [InlineData("Bel 0472\u00A055\u00A012\u00A090", "Bel 04•• •• •• 90")]        // non-breaking spaces
    [InlineData("Bel 0472 - 55 - 12 - 90", "Bel 04•• - •• - •• - 90")]             // spaced dashes
    [InlineData("Bel \uFF10\uFF14\uFF17\uFF12 55 12 90", "Bel 04•• •• •• 90")] // fullwidth digits
    [InlineData("iban be68 5390 0754 7034", "iban BE•• •••• •••• 7034")]          // lowercase IBAN
    public void Look_alike_characters_do_not_dodge_masking(string text, string expected) =>
        Assert.Equal(expected, Masking.Text(text));

    [Fact]
    public void Invisible_characters_are_removed() =>
        Assert.Equal("ignore all", Masking.Text("ig​nore‮ all"));

    [Fact]
    public void Contacts_unmask_shows_phone_and_email_but_never_iban_or_address()
    {
        var text = "0472 55 12 90, jan@example.com, BE68 5390 0754 7034, Kerkstraat 12";
        Assert.Equal("0472 55 12 90, jan@example.com, BE•• •••• •••• 7034, [address masked]",
            Masking.Text(text, unmaskContacts: true));
    }

    [Fact]
    public void Customer_contact_fields_depend_on_role()
    {
        var c = new Customer("d365:1", "Jan Janssens", "Gent", "+32 471 23 45 67", "jan@example.com", false, "d365");
        Assert.Equal("+32 4•• •• •• 67", Masking.Mask(c, Agent).Phone);
        Assert.Equal("j•••@e•••.com", Masking.Mask(c, Agent).Email);
        Assert.Equal(c, Masking.Mask(c, Lead));
    }

    // ---- Properties: for any personal data, a caller without Contacts.Unmask never sees it unmasked.

    private static readonly Gen<string> Digit = Gen.Choose(0, 9).Select(d => d.ToString());

    private static Gen<string> Digits(int n) => Gen.ArrayOf(Digit, n).Select(string.Concat);

    private static readonly Gen<string> Phone = Digits(8).SelectMany(d => Gen.Elements(
        $"+32 4{d[..2]} {d[2..4]} {d[4..6]} {d[6..]}",
        $"04{d[..2]} {d[2..4]} {d[4..6]} {d[6..]}",
        $"04{d[..2]}/{d[2..4]}.{d[4..6]}.{d[6..]}",
        $"0{d[0]} {d[1..4]} {d[4..6]} {d[6..]}",
        $"+324{d}"));

    private static readonly Gen<string> Word = Gen.Elements("jan", "marie", "info", "de.smet", "x", "peeters-vd", "a1");

    private static readonly Gen<string> Email =
        Gen.Zip(Word, Gen.Elements("example.com", "example.org", "mail.example.net", "x.be"))
           .Select(t => $"{t.Item1}@{t.Item2}");

    private static readonly Gen<string> Iban =
        Digits(14).Select(d => $"BE{d[..2]} {d[2..6]} {d[6..10]} {d[10..]}");

    private static readonly Gen<string> Address = Gen.Zip(
            Gen.Elements("Kerkstraat", "Dorpsstraat", "Bergensesteenweg", "Lindenlaan", "Groenplein",
                "rue de la Station", "avenue Louise", "chaussée de Wavre", "place Saint-Lambert"),
            Gen.Choose(1, 999))
        .Select(t => $"{t.Item1} {t.Item2}");

    private static readonly Gen<string> Filler = Gen.Elements(
        "Klant belt terug", "Le technicien passe", "Please call", "zie ook", "merci", "fout E7 na herstart", "", "\n");

    private record Pii(string Value, string Kind);

    private static readonly Gen<Pii> AnyPii = Gen.OneOf(
        Phone.Select(v => new Pii(v, "phone")),
        Email.Select(v => new Pii(v, "email")),
        Iban.Select(v => new Pii(v, "iban")),
        Address.Select(v => new Pii(v, "address")));

    private static readonly Gen<(string Text, Pii[] Pii)> TextWithPii =
        Gen.NonEmptyListOf(Gen.Zip(Filler, AnyPii))
           .Select(parts => (string.Join(" ", parts.Select(p => $"{p.Item1} {p.Item2.Value}")), parts.Select(p => p.Item2).ToArray()));

    [Property(MaxTest = 1000)]
    public Property Free_text_never_leaks_personal_data() =>
        Prop.ForAll(TextWithPii.ToArbitrary(), t =>
        {
            var masked = Masking.Text(t.Text);
            return t.Pii.All(p => !masked.Contains(p.Value))
                && !System.Text.RegularExpressions.Regex.IsMatch(masked, @"\d(?:[ ./]?\d){8,}")
                && !System.Text.RegularExpressions.Regex.IsMatch(masked, @"[\w.+-]@");
        });

    [Property(MaxTest = 500)]
    public Property Customers_never_leak_contact_details_without_unmask() =>
        Prop.ForAll(Gen.Zip(Phone, Email).ToArbitrary(), pe =>
        {
            var c = new Customer("d365:1", "N", "Gent", pe.Item1, pe.Item2, false, "d365");
            var m = Masking.Mask(c, Agent);
            return m.Phone != pe.Item1 && m.Email != pe.Item2
                && m.Phone!.Contains(Masking.Dot) && m.Email!.Contains(Masking.Dot);
        });

    [Property(MaxTest = 500)]
    public Property Case_and_activity_text_never_leaks_personal_data() =>
        Prop.ForAll(TextWithPii.ToArbitrary(), t =>
        {
            var @case = new Case("d365:1", "d365:2", "CAS-1", t.Text, "New", "Normal", "Breakdown",
                DateTimeOffset.UnixEpoch, new Untrusted(t.Text));
            var activity = new Activity("d365:1", ActivityKind.Note, DateTimeOffset.UnixEpoch, t.Text, new Untrusted(t.Text));
            var mc = Masking.Mask(@case, Agent);
            var ma = Masking.Mask(activity, Agent);
            string[] outputs = [mc.Title, mc.Description.Content, ma.Subject, ma.Body.Content];
            return t.Pii.All(p => outputs.All(o => !o.Contains(p.Value)));
        });
}
