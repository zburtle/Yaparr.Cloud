using System.Globalization;
using System.Text;

namespace Yaparr.Cloud;

/// <summary>The log reports in the admin portal (<c>/admin/logs</c>): the list, one report, its text as a file, and removing it. For a signed-in admin only.</summary>
internal static class LogReportPages
{
    /// <param name="admin">The portal's group of addresses, which answer 404 until there is an admin.</param>
    public static void MapLogReportPages(this RouteGroupBuilder admin, ServiceOptions options)
    {
        admin.MapGet("/logs", (HttpContext http, LogReportStore store, string? from) =>
            AdminPortal.CurrentOf(http) is { } session
                ? Responses.Html(http, List(session, options, store.List(), from))
                : Results.Redirect("/admin/login"));

        admin.MapGet("/logs/view", (HttpContext http, LogReportStore store, string? id) =>
            AdminPortal.CurrentOf(http) is not { } session ? Results.Redirect("/admin/login")
            : store.Open(id) is { } found
                ? Responses.Html(http, One(session, found.Entry, found.Report))
                : Responses.Html(http, AdminPages.Result("There is no such report", "It may have been deleted, or have got too old."), StatusCodes.Status404NotFound));

        admin.MapGet("/logs/download", (HttpContext http, LogReportStore store, string? id) =>
        {
            if (AdminPortal.CurrentOf(http) == null) return Results.Redirect("/admin/login");
            if (store.Open(id) is not { } found) return Results.NotFound();
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            // As a file to save, never a page: it is a stranger's text.
            return Results.File(Encoding.UTF8.GetBytes(AsText(found.Report)), "text/plain; charset=utf-8", $"yaparr-log-{found.Entry.Received.UtcDateTime:yyyyMMdd-HHmm}-{found.Entry.Id[..8]}.txt");
        });

        admin.MapPost("/logs/delete", (HttpContext http, LogReportStore store) => AdminPortal.PostOf(http, (_, form) =>
        {
            store.Delete(form["id"].ToString());
            return Task.FromResult(Results.Redirect("/admin/logs"));
        })).DisableAntiforgery();
    }

    private static string E(string? text) => AdminPages.E(text);

    private static string When(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    private static string Who(string name) => name.Length > 0 ? E(name) : "<span class=\"muted\">No name</span>";

    // What says something went wrong stands out.
    private static string Pills(IEnumerable<string> triggers) => string.Join(" ", triggers.Select(t =>
        $"<span class=\"pill{(t is "crash" or "user-report" ? " bad" : t.EndsWith("-failed", StringComparison.Ordinal) || t == "connection-dropped" ? " warn" : "")}\">{E(t)}</span>"));

    private static string List(AdminSession session, ServiceOptions options, IReadOnlyList<LogReportEntry> all, string? from)
    {
        var shown = string.IsNullOrEmpty(from) ? all : all.Where(r => r.Name == from).ToList();
        var rows = string.Concat(shown.Select(r => $"""
            <tr><td><a href="/admin/logs/view?id={r.Id}">{When(r.Received)}</a></td>
            <td>{(r.Name.Length > 0 ? $"<a href=\"/admin/logs?from={Uri.EscapeDataString(r.Name)}\">{E(r.Name)}</a>" : Who(r.Name))}<div class="muted small">{E(r.App)} {E(r.Version)}</div></td>
            <td class="wraps">{Pills(r.Triggers)}{(r.Comment.Length > 0 ? $"<div>“{E(r.Comment)}”</div>" : "")}</td></tr>
            """));
        var empty = !options.LogReports ? "Log reports are turned off. Set Service__LogReports to true to receive them." : "No reports yet.";
        return AdminPages.Shell("Logs", $"""
            <p><a href="/admin">← Overview</a></p>
            <section class="card">
            <header><div><h2>Logs{(string.IsNullOrEmpty(from) ? "" : " from " + E(from))}</h2><p class="muted small">Sent by people who turned on "Send logs to the developer". Kept {options.LogReportKeepDays} days. A name is whatever the sender typed.</p></div>
            {(string.IsNullOrEmpty(from) ? "" : "<a class=\"btn secondary small\" href=\"/admin/logs\">Show everyone</a>")}</header>
            {(shown.Count == 0 ? $"<div class=\"empty\">{E(empty)}</div>" : $"""
            <div class="scroll"><table>
            <thead><tr><th>Received</th><th>From</th><th>What happened</th></tr></thead>
            <tbody>
            {rows}
            </tbody></table></div>
            """)}
            </section>
            """, session.User, session.Csrf);
    }

    private static string One(AdminSession session, LogReportEntry entry, LogReport report) => AdminPages.Shell("Log report", $"""
        <p><a href="/admin/logs">← All logs</a></p>
        <section class="card">
        <header><div><h2>{Who(entry.Name)} · {When(entry.Received)}</h2><p class="muted small">{E(entry.App)} {E(entry.Version)} · {E(entry.System)}</p></div>
        <div class="actions-row"><a class="btn secondary small" href="/admin/logs/download?id={entry.Id}">Download</a>
        <form method="post" action="/admin/logs/delete">{AdminPages.Token(session.Csrf)}<input type="hidden" name="id" value="{entry.Id}"><button class="btn link-danger" type="submit">Delete</button></form></div></header>
        <div class="body">
        <p>{Pills(entry.Triggers)}</p>
        {(string.IsNullOrWhiteSpace(report.Comment) ? "" : $"<p><strong>They said:</strong> {E(report.Comment)}</p>")}
        {(report.Summary is { Length: > 0 } summary ? $"<h2>Summary</h2><pre class=\"log\">{E(string.Join('\n', summary))}</pre>" : "")}
        <h2>Log</h2>
        <pre class="log">{E(report.Log)}</pre>
        </div>
        </section>
        """, session.User, session.Csrf);

    private static string AsText(LogReport r) =>
        $"From: {r.Name ?? "no name"}\nApp: {r.App} {r.Version}\nSystem: {r.System}\nWhen: {r.Created:yyyy-MM-dd HH:mm:ss zzz}\n"
        + $"What happened: {string.Join(", ", r.Triggers ?? [])}\nThey said: {r.Comment}\n\nSummary\n{string.Join('\n', r.Summary ?? [])}\n\nLog\n{r.Log}\n";
}
