using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Eve.Identity;
using Microsoft.AspNetCore.Http;

namespace Eve.Host;

internal static class OperatorPages
{
    internal sealed record Page(string Title, string? Command, string? Search = null);

    internal static readonly Dictionary<string, Page> Pages = new()
    {
        ["/"] = new("Overview", "status"),
        ["/accounts"] = new("Accounts", "accounts", "Account ID or part of a name"),
        ["/bans"] = new("Active bans", "bans"),
        ["/operations"] = new("Operations", null),
        ["/petitions"] = new("Petitions", "petitions", "Petition ID or blank for the open queue"),
        ["/reports"] = new("Bot reports", "reports", "State (open, done or blank for all)"),
        ["/audit"] = new("Staff action log", "audit", "Filters (actor=, command=, target=, character=, since=, before=)"),
    };

    internal sealed record Operation(string Page, string Command, string Label, string? Id = null, string? Text = null)
    {
        internal string Arguments(IFormCollection form)
        {
            var id = Id is null ? "" : form["id"].ToString().Trim();
            var text = Text is null ? "" : form["text"].ToString().Trim();
            if (Id is not null && (!long.TryParse(id, out var number) || number <= 0))
                throw new ArgumentException("Expected a positive ID.");
            if (Text is not null && text.Length == 0) throw new ArgumentException("Enter the required value.");
            return (id + " " + text).Trim();
        }
    }

    internal static readonly Dictionary<string, Operation> Actions = new Operation[]
    {
        new("accounts", "grant", "Grant roles", "Account ID", "Roles (ROLE+ROLE)"),
        new("accounts", "revoke", "Revoke roles", "Account ID", "Roles (ROLE+ROLE)"),
        new("bans", "ban", "Ban", "Account ID", "Reason, optionally prefixed with until YYYY-MM-DDTHH:mm:ssZ"),
        new("bans", "unban", "Lift ban", "Account ID"),
        new("operations", "announce", "Announce", Text: "all MESSAGE, system ID MESSAGE or corp ID MESSAGE"),
        new("operations", "stop", "Plan stop", Text: "YYYY-MM-DDTHH:mm:ssZ REASON"),
        new("operations", "restart", "Plan restart", Text: "YYYY-MM-DDTHH:mm:ssZ REASON"),
        new("operations", "cancelstop", "Cancel planned stop"),
        new("operations", "maintenance", "Set maintenance", Text: "on or off"),
        new("petitions", "answer", "Send reply", "Petition ID", "Public reply"),
        new("petitions", "closepetition", "Close petition", "Petition ID"),
        new("reports", "report", "Update report", "Report ID", "State (open or done)"),
    }.ToDictionary(action => "/" + action.Command);

    private static string H(string? value) => HtmlEncoder.Default.Encode(value ?? "");

    private static string Form(string path, string token, string fields, string label) =>
        $"""
        <form method="post" action="{H(path)}"><input type="hidden" name="csrf" value="{H(token)}">
        {fields}<button>{H(label)}</button></form>
        """;

    internal static string Login(string token) => Document("Staff sign-in", "", Form("/login", token,
        """
        <label>Account<input required name="name" autocomplete="username"></label>
        <label>Password<input required name="password" type="password" autocomplete="current-password"></label>
        """, "Sign in"));

    internal static string Error(string message) => Document("Request failed", "",
        $"<p>{H(message)}</p><a href=\"/\">Overview</a> · <a href=\"/login\">Sign in</a>");

    private static string Navigation(LoggedIn actor, string token)
    {
        var links = new StringBuilder("<nav>");
        foreach (var (path, page) in Pages)
            if (OperatorCommands.CanRun(unchecked((long)actor.Role), page.Command ?? "announce"))
                links.Append($"<a href=\"{H(path)}\">{H(page.Title)}</a>");
        return links.Append(Form("/logout", token, "", "Sign out")).Append("</nav>").ToString();
    }

    internal static string Result(LoggedIn actor, string token, string result) =>
        Document("Command result", Navigation(actor, token), $"<p>{H(result)}</p>");

    internal static string Render(LoggedIn actor, string token, Page page, string query, string rows)
    {
        var body = new StringBuilder();
        if (page.Search is not null)
            body.Append($"<form><label>{H(page.Search)}<input name=\"q\" value=\"{H(query)}\"></label><button>Search</button></form>");
        if (page.Command == "status")
        {
            var version = typeof(OperatorWeb).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            body.Append($"<p>Host version {H(version)}</p>");
        }

        body.Append("<section>");
        foreach (var (path, action) in Actions)
        {
            if (action.Page != (page.Command ?? "operations") && !(page.Command == "accounts" && action.Page == "bans")) continue;
            if (!OperatorCommands.CanRun(unchecked((long)actor.Role), action.Command)) continue;
            var fields = "";
            if (action.Id is not null)
            {
                var id = page.Command == "petitions" && int.TryParse(query, out _) ? query : "";
                fields += $"<label>{H(action.Id)}<input required inputmode=\"numeric\" name=\"id\" value=\"{H(id)}\"></label>";
            }
            if (action.Text is not null)
                fields += $"<label>{H(action.Text)}<textarea required name=\"text\"></textarea></label>";
            body.Append(Form(path, token, fields, action.Label));
        }
        body.Append("</section>");
        foreach (var row in rows.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!row.StartsWith('{'))
            {
                body.Append($"<p>{H(row)}</p>");
                continue;
            }
            using var json = JsonDocument.Parse(row);
            body.Append("<article>");
            if (page.Command == "petitions" && query.Length == 0)
                body.Append($"<a href=\"/petitions?q={json.RootElement.GetProperty("id").GetInt32()}\">Read thread</a>");
            AppendFields(body, json.RootElement);
            body.Append("</article>");
        }
        return Document(page.Title, Navigation(actor, token), body.ToString());
    }

    private static void AppendFields(StringBuilder body, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) AppendFields(body, item);
            return;
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            body.Append(H(value.ToString()));
            return;
        }
        body.Append("<dl>");
        foreach (var field in value.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.Null) continue;
            body.Append($"<dt>{H(field.Name.Replace('_', ' '))}</dt><dd>");
            AppendFields(body, field.Value);
            body.Append("</dd>");
        }
        body.Append("</dl>");
    }

    private static string Document(string title, string nav, string body) => $$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{H(title)}} | Eve.Host</title>
        <style>
        *{box-sizing:border-box}body{margin:auto;padding:1rem;max-width:64rem;background:#101820;color:#eef4fc;
        font:1rem/1.5 system-ui,sans-serif;overflow-wrap:anywhere}nav{display:flex;align-items:center;flex-wrap:wrap;gap:.7rem}
        a,dt{color:#86dcff}nav a{padding:.5rem 0}section{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,17rem),1fr));gap:.8rem}
        form,article,p{background:#1b2937;border-radius:.5rem;padding:1rem;margin:.6rem 0}nav form{padding:0;margin:0 0 0 auto}
        input,textarea,button{font:inherit;padding:.65rem;border:1px solid #678299;border-radius:.3rem}
        input,textarea{display:block;width:100%;margin:.3rem 0 .8rem;background:#101820;color:inherit}
        button{background:#94e3ff;color:#102333;font-weight:600;cursor:pointer}
        dl{display:grid;grid-template-columns:minmax(5rem,25%) 1fr;gap:.35rem .7rem}dd{margin:0;white-space:pre-wrap}
        dd:has(dl){grid-column:1/-1}dd dl{border-top:1px solid #678299;padding-top:.6rem}
        </style></head><body><header>Eve.Host · Staff</header>{{nav}}<main><h1>{{H(title)}}</h1>{{body}}</main></body></html>
        """;
}
