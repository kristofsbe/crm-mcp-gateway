using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Gateway.Domain;

/// <summary>
/// The one place where personal data is masked. Applied after mapping, to every
/// record that leaves the gateway. Phone and email are shown in full only to callers with
/// <see cref="Roles.ContactsUnmask"/>; IBANs and street addresses are always masked.
/// </summary>
public static partial class Masking
{
    public const char Dot = '•';

    public static Customer Mask(Customer c, Caller caller)
    {
        var unmask = caller.Has(Roles.ContactsUnmask);
        return c with
        {
            Name = Text(c.Name, unmask),
            City = Text(c.City, unmask),
            Phone = c.Phone is null || unmask ? c.Phone : Phone(c.Phone),
            Email = c.Email is null || unmask ? c.Email : Email(c.Email),
        };
    }

    public static Case Mask(Case c, Caller caller)
    {
        var unmask = caller.Has(Roles.ContactsUnmask);
        return c with
        {
            Title = Text(c.Title, unmask),
            Description = new Untrusted(Text(c.Description.Content, unmask)),
        };
    }

    public static Activity Mask(Activity a, Caller caller)
    {
        var unmask = caller.Has(Roles.ContactsUnmask);
        return a with
        {
            Subject = Text(a.Subject, unmask),
            Body = new Untrusted(Text(a.Body.Content, unmask)),
        };
    }

    public static CaseDetail Mask(CaseDetail d, Caller caller) => new(
        Mask(d.Case, caller),
        Mask(d.Customer, caller),
        d.Activities.Select(a => Mask(a, caller)).ToList());

    /// <summary>
    /// Masks personal data inside free text and removes invisible characters
    /// (zero-width, bidi overrides), so a human and the model read the same text.
    /// </summary>
    public static string Text(string text, bool unmaskContacts = false)
    {
        text = Normalize(text);
        text = IbanPattern().Replace(text, m => Iban(m.Value));
        text = AddressPattern().Replace(text, "[address masked]");
        if (unmaskContacts) return text;
        text = EmailPattern().Replace(text, m => Email(m.Value));
        return MaskPhones(text);
    }

    private static string MaskPhones(string text) => PhonePattern().Replace(text, m =>
    {
        // "28/11/2026 0472 55 12 90" is one run: keep the date, keep looking in the rest.
        var date = DatePrefix().Match(m.Value);
        if (date.Success) return date.Value + MaskPhones(m.Value[date.Length..]);
        return Phone(m.Value);
    });

    /// <summary><c>+32 471 23 45 67</c> → <c>+32 4•• •• •• 67</c>; <c>0472 55 12 90</c> → <c>04•• •• •• 90</c>.</summary>
    public static string Phone(string phone)
    {
        var keepStart = phone.TrimStart().StartsWith('+') ? 3 : 2;
        var total = DigitCount(phone);
        var sb = new StringBuilder(phone.Length);
        var seen = 0;
        foreach (var ch in phone)
        {
            if (!char.IsAsciiDigit(ch)) { sb.Append(ch); continue; }
            seen++;
            sb.Append(seen <= keepStart || seen > total - 2 ? ch : Dot);
        }
        return sb.ToString();
    }

    /// <summary><c>jan.janssens@example.com</c> → <c>j•••@e•••.com</c>.</summary>
    public static string Email(string email)
    {
        var at = email.IndexOf('@');
        var lastDot = email.LastIndexOf('.');
        if (at <= 0 || lastDot < at) return new string(Dot, 3);
        return $"{email[0]}{Dot}{Dot}{Dot}@{email[at + 1]}{Dot}{Dot}{Dot}{email[lastDot..]}";
    }

    /// <summary><c>BE68 5390 0754 7034</c> → <c>BE•• •••• •••• 7034</c>.</summary>
    public static string Iban(string iban)
    {
        var compact = iban.Replace(" ", "").ToUpperInvariant();
        var sb = new StringBuilder(compact[..2]);
        for (var i = 2; i < compact.Length; i++)
        {
            if (i % 4 == 0) sb.Append(' ');
            sb.Append(i >= compact.Length - 4 ? compact[i] : Dot);
        }
        return sb.ToString();
    }

    private static int DigitCount(string s) => s.Count(char.IsAsciiDigit);

    /// <summary>
    /// Folds look-alike characters (fullwidth digits, non-breaking spaces) to plain ones, so the
    /// patterns below can't be dodged, and drops invisible characters (zero-width, bidi overrides).
    /// </summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
        {
            if (c is '\n' or '\t') sb.Append(c);
            else if (char.IsWhiteSpace(c)) sb.Append(' ');
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format && !char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}")]
    private static partial Regex EmailPattern();

    // Nine or more digits with short separators between them (a phone number), so dates,
    // amounts and case numbers stay readable. Adjacent numbers merge into one masked run.
    [GeneratedRegex(@"(?<![\w•])(?:\+|00)?\d(?:[ \t./()-]{0,3}\d){8,}(?![\w•])")]
    private static partial Regex PhonePattern();

    [GeneratedRegex(@"^(?:\d{1,2}[./-]\d{1,2}[./-]\d{2,4}|\d{4}-\d{2}-\d{2})")]
    private static partial Regex DatePrefix();

    [GeneratedRegex(@"\b[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,3})?\b", RegexOptions.IgnoreCase)]
    private static partial Regex IbanPattern();

    // Belgian Dutch and French street names with a house number, plus English "12 Main Street".
    [GeneratedRegex(
        @"(?:\b[\p{L}'-]+(?:straat|laan|weg|plein|steenweg|dreef|lei|baan|dijk|kaai|markt|singel|hof|pad|veld)\s+\d{1,4}[a-zA-Z]?(?:\s*(?:bus|b)\s*\d+)?)"
        + @"|(?:\b(?:rue|avenue|av\.|chaussée|boulevard|bd|place|chemin|route|allée|quai|impasse|square|clos)\s+(?:[\p{L}'’.-]+\s+){1,5}?\d{1,4}[a-zA-Z]?\b)"
        + @"|(?:\b\d{1,4}\s+(?:[\p{Lu}][\p{L}'-]+\s){1,3}(?:Street|St\.|Road|Rd\.|Avenue|Ave\.|Lane|Drive)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();
}
