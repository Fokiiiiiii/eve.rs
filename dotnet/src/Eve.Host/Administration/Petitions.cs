using Eve.Data;
using Eve.Host.Persistence;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Npgsql;

namespace Eve.Host;

internal sealed class Petitions(NpgsqlDataSource source, string schema, ConnectedSessions sessions, StaffAuditStore audit)
{
    private readonly string _support = Sql.QuoteSchema(schema);

    internal async ValueTask<PyValue?> InvokeAsync(ServiceCall call)
    {
        var character = call.Session.CharacterId;
        var staff = GameMasterRoles.Has(call.Session, GameMasterRoles.Petitionee);
        var ct = call.Cancellation;
        switch (call.Method)
        {
            case "IsZendeskEnabled" or "IsZendeskSwapEnabled": return PyBool.False;
            case "GetCategoryHierarchicalInfo":
                // The window shows the entries of its own language, else those of LOCALE_SHORT_ENGLISH (petitionWindow.py).
                return new PyList([
                    new PyDict([new(new PyInt(1), new PyTuple([new PyStr("Support"), new PyStr("en-us")]))]),
                    new PyDict([new(new PyInt(1), new PyDict([new(new PyInt(1), new PyTuple([new PyStr("General"), new PyStr("en-us")]))]))]),
                    new PyDict([new(new PyInt(1), new PyStr("Describe your request."))]), new PyDict([])]);
            case "GetCategories":
                return new PyList([Py.KeyVal(("categoryID", new PyInt(1)), ("displayName", new PyStr("General")))]);
            case "GetQueues":
                return new PyList([Py.KeyVal(("queueID", new PyInt(1)), ("queueName", new PyStr("Support")))]);
            case "MayPetition": return new PyInt(character is > 0 ? 1 : -4);
            case "HasOpenTickets":
                await using (var connection = await source.OpenConnectionAsync(ct))
                    return await Sql.ScalarAsync(connection, null,
                        $"SELECT EXISTS(SELECT 1 FROM {_support}.petitions WHERE owner_id = $1 AND NOT closed)", ct, character) is true
                        ? PyBool.True : PyBool.False;
            case "GetMyPetitionsEx" or "GetPetitionQueue" or "GetClaimedPetitions":
                if (call.Method != "GetMyPetitionsEx") GameMasterRoles.Require(call.Session, GameMasterRoles.Petitionee);
                if (call.Method == "GetPetitionQueue" && Id(call) != 1) throw MachoErrors.Notice("Unknown support queue.");
                return await ListAsync(call.Method, character, ct);
            case "GetUnreadMessages" or "GetPetitionMessages":
                return await MessagesAsync(character, call.Method == "GetUnreadMessages" ? null : Id(call), staff, ct);
        }

        if (call.Method is not ("CreatePetition" or "MarkAsRead" or "PetitionerChat" or "PetitioneeChat" or
            "ClosePetition" or "ClaimPetition" or "UnClaimPetition" or "CancelPetition" or "DeletePetition" or
            "AddPetitionRating" or "UpdatePetitionRating")) return null;
        if (character is not > 0) throw MachoErrors.Notice("Select a character first.");
        try
        {
            if (call.Method == "CreatePetition")
            {
                if (JsSemantics.ToPositiveInteger(call.Arg(2)) != 1) throw MachoErrors.Notice("Unknown support category.");
                var subject = Text(call, 0);
                var body = Text(call, 1);
                await using var connection = await source.OpenConnectionAsync(ct);
                var created = (int)(await Sql.ScalarAsync(connection, null,
                    $"INSERT INTO {_support}.petitions(owner_id, subject, body) VALUES ($1, $2, $3) RETURNING id",
                    ct, character, subject, body))!;
                Notify(character.Value, "OnPetitionCreated", new PyInt(created));
                foreach (var session in sessions.Snapshot())
                    if (GameMasterRoles.Has(session, GameMasterRoles.Petitionee))
                        session.SendNotification("OnNewPetition", "clientID", new PyInt(created));
                return PyBool.True;
            }

            var id = Id(call);
            if (call.Method is "AddPetitionRating" or "UpdatePetitionRating")
            {
                var responseTime = Rating(call, 1);
                var helpfulness = Rating(call, 2);
                var attitude = Rating(call, 3);
                var comment = JsSemantics.StringValue(call.Arg(4)) ?? throw MachoErrors.Notice("Invalid rating comment.");
                var adding = call.Method == "AddPetitionRating";
                // A FILETIME is above the safe integers of ToPositiveInteger.
                long? date = adding ? call.Arg(5) is PyLong { Value: > 0 } at ? (long)at.Value : 0 : null;
                if (date is 0) throw MachoErrors.Notice("Invalid rating date.");

                await using var connection = await source.OpenConnectionAsync(ct);
                if (await Sql.ExecuteAsync(connection, null, $"""
                    UPDATE {_support}.petitions
                    SET response_time_rating = CASE WHEN $7::bigint IS NULL OR rating_datetime IS NULL THEN $3 ELSE response_time_rating END,
                        helpfulness_rating = CASE WHEN $7::bigint IS NULL OR rating_datetime IS NULL THEN $4 ELSE helpfulness_rating END,
                        attitude_rating = CASE WHEN $7::bigint IS NULL OR rating_datetime IS NULL THEN $5 ELSE attitude_rating END,
                        rating_comment = CASE WHEN $7::bigint IS NULL OR rating_datetime IS NULL THEN $6 ELSE rating_comment END,
                        rating_datetime = COALESCE(rating_datetime, $7::bigint)
                    WHERE id = $1 AND owner_id = $2 AND closed AND NOT deleted
                        AND ($7::bigint IS NOT NULL OR rating_datetime IS NOT NULL)
                    """, ct, id, character, responseTime, helpfulness, attitude, comment, date) == 0)
                    throw MachoErrors.Notice("Petition rating unavailable.");
                return PyNone.Instance;
            }
            if (call.Method == "MarkAsRead")
            {
                await using var connection = await source.OpenConnectionAsync(ct);
                await Sql.ExecuteAsync(connection, null, $"""
                    UPDATE {_support}.petition_messages m SET unread = false FROM {_support}.petitions p
                    WHERE m.id = $1 AND p.id = m.petition_id AND p.owner_id = $2 AND NOT m.comment
                    """, ct, id, character);
                return PyNone.Instance;
            }
            if (call.Method == "PetitionerChat")
            {
                await AppendAsync(id, character, Text(call, 1), false, false, ct);
                return PyNone.Instance;
            }
            if (call.Method is "CancelPetition" or "DeletePetition")
            {
                await using var connection = await source.OpenConnectionAsync(ct);
                var change = call.Method == "CancelPetition" ? "closed = true" : "deleted = true";
                if (await Sql.ExecuteAsync(connection, null,
                    $"UPDATE {_support}.petitions SET {change}, touched_at = now() WHERE id = $1 AND owner_id = $2 AND closed = $3 AND NOT deleted",
                    ct, id, character, call.Method == "DeletePetition") == 0) throw MachoErrors.Notice("Petition unavailable.");
                return PyBool.True;
            }

            GameMasterRoles.Require(call.Session, GameMasterRoles.Petitionee);
            return await audit.RunAsync(call, $"petitioner.{call.Method}", id.ToString(), async () =>
            {
                if (call.Method == "PetitioneeChat")
                    await AnswerAsync(id, character, Text(call, 1), JsSemantics.Truthy(call.Arg(2)), ct);
                else if (call.Method == "ClosePetition")
                    await CloseAsync(id, ct, character);
                else
                {
                    var claim = call.Method == "ClaimPetition";
                    await using var connection = await source.OpenConnectionAsync(ct);
                    var owner = await Sql.ScalarAsync(connection, null, $"""
                        UPDATE {_support}.petitions SET assignee = CASE WHEN $3 THEN $2 ELSE NULL END, touched_at = now()
                        WHERE id = $1 AND NOT closed AND owner_id <> $2
                          AND (($3 AND assignee IS NULL) OR (NOT $3 AND assignee = $2)) RETURNING owner_id
                        """, ct, id, character, claim);
                    if (owner is not long player) throw MachoErrors.Notice("Petition unavailable.");
                    Notify(player, "OnAssignPetition", new PyInt(id), claim ? new PyLong(character.Value) : PyNone.Instance);
                    return new PyInt(1);
                }
                return PyNone.Instance;
            });
        }
        catch (ArgumentException error) { throw MachoErrors.Notice(error.Message); }
    }

    private async Task<PyList> ListAsync(string method, long? character, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = Sql.Command(connection, null, $"""
            SELECT id, owner_id, subject, body, created_at, touched_at, closed, assignee IS NOT NULL, waiting,
                response_time_rating, helpfulness_rating, attitude_rating, rating_comment, rating_datetime
            FROM {_support}.petitions WHERE NOT deleted AND CASE $1
                WHEN 'GetMyPetitionsEx' THEN owner_id = $2
                WHEN 'GetClaimedPetitions' THEN assignee = $2 AND NOT closed
                ELSE NOT closed AND assignee IS NULL END ORDER BY touched_at DESC, id DESC
            """, method, character);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<PyValue>();
        while (await reader.ReadAsync(ct))
            rows.Add(Py.KeyVal(("petitionID", new PyInt(reader.GetInt32(0))), ("petitionerID", new PyLong(reader.GetInt64(1))),
                ("subject", new PyWString(reader.GetString(2))), ("petition", new PyWString(reader.GetString(3))),
                ("createDate", new PyLong(reader.GetDateTime(4).ToFileTimeUtc())), ("touchDate", new PyLong(reader.GetDateTime(5).ToFileTimeUtc())),
                ("closed", Flag(reader.GetBoolean(6))), ("claimed", Flag(reader.GetBoolean(7))), ("updated", Flag(reader.GetBoolean(8))),
                ("deleted", new PyInt(0)), ("categoryID", new PyInt(1)), ("properties", PyNone.Instance),
                ("responseTimeRating", reader.IsDBNull(9) ? PyNone.Instance : new PyInt(reader.GetInt32(9))),
                ("helpfulnessRating", reader.IsDBNull(10) ? PyNone.Instance : new PyInt(reader.GetInt32(10))),
                ("attitudeRating", reader.IsDBNull(11) ? PyNone.Instance : new PyInt(reader.GetInt32(11))),
                ("ratingComment", reader.IsDBNull(12) ? PyNone.Instance : new PyWString(reader.GetString(12))),
                ("ratingDateTime", reader.IsDBNull(13) ? PyNone.Instance : new PyLong(reader.GetInt64(13)))));
        return new PyList(rows);
    }

    private async Task<PyList> MessagesAsync(long? character, int? id, bool staff, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = Sql.Command(connection, null, $"""
            SELECT m.id, m.petition_id, m.sender_id, m.body, m.sent_at, m.comment
            FROM {_support}.petition_messages m JOIN {_support}.petitions p ON p.id = m.petition_id
            WHERE NOT p.deleted AND CASE WHEN $1::integer IS NULL THEN p.owner_id = $2 AND m.unread AND NOT m.comment
                ELSE p.id = $1 AND ($3 OR (p.owner_id = $2 AND NOT m.comment)) END
            ORDER BY m.id DESC
            """, id, character, staff);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<PyValue>();
        while (await reader.ReadAsync(ct))
            rows.Add(Py.KeyVal(("messageID", new PyInt(reader.GetInt32(0))), ("petitionID", new PyInt(reader.GetInt32(1))),
                ("senderID", reader.IsDBNull(2) ? PyNone.Instance : new PyLong(reader.GetInt64(2))),
                ("text", new PyWString(reader.GetString(3))), ("sentDate", new PyLong(reader.GetDateTime(4).ToFileTimeUtc())),
                ("comment", Flag(reader.GetBoolean(5)))));
        return new PyList(rows);
    }

    internal async Task<string> ReadAsync(int? id, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = Sql.Command(connection, null, $"""
            SELECT row_to_json(t)::text FROM (
                SELECT p.id, p.owner_id, p.subject, p.created_at, p.touched_at, p.closed, p.assignee, p.waiting,
                    CASE WHEN $1::integer IS NOT NULL THEN p.body END AS body,
                    (SELECT json_agg(m ORDER BY m.id) FROM {_support}.petition_messages m
                    WHERE m.petition_id = p.id AND $1::integer IS NOT NULL) AS messages
                FROM {_support}.petitions p WHERE CASE WHEN $1 IS NULL THEN NOT closed ELSE id = $1 END
                ORDER BY touched_at DESC, id DESC LIMIT 100) t
            """, id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetString(0));
        return rows.Count == 0 ? "No petitions." : string.Join('\n', rows);
    }

    internal Task<string> AnswerAsync(int id, long? sender, string body, bool comment, CancellationToken ct) =>
        AppendAsync(id, sender, body, true, comment, ct);

    private async Task<string> AppendAsync(int id, long? sender, string body, bool staff, bool comment, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = Sql.Command(connection, null, $"""
            WITH target AS (
                UPDATE {_support}.petitions SET touched_at = now(), waiting = CASE WHEN $5 THEN waiting ELSE $4 END
                WHERE id = $1 AND NOT closed AND CASE WHEN $4 THEN $2::bigint IS NULL OR assignee IS NULL OR assignee = $2
                    ELSE owner_id = $2 END RETURNING id, owner_id, assignee
            ), message AS (
                INSERT INTO {_support}.petition_messages(petition_id, sender_id, body, staff, comment, unread)
                SELECT id, $2, $3, $4, $5, $4 AND NOT $5 FROM target RETURNING id
            ) SELECT owner_id, assignee, message.id FROM target CROSS JOIN message
            """, id, sender, body, staff, comment);
        long owner;
        long? assignee;
        int message;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new ArgumentException("No such open petition.");
            owner = reader.GetInt64(0);
            assignee = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            message = reader.GetInt32(2);
        }
        if (!comment && (staff ? owner : assignee) is { } recipient)
            Notify(recipient, "OnPetitionMessage", new PyInt(id), sender is { } from ? new PyLong(from) : PyNone.Instance,
                new PyWString(body), new PyInt(message));
        if (sender is { } author && (comment || author != (staff ? owner : assignee)))
            Notify(author, "OnPetitionMessage", new PyInt(id), new PyLong(author), new PyWString(body), new PyInt(message));
        return $"Message {message} saved.";
    }

    internal async Task<string> CloseAsync(int id, CancellationToken ct, long? staff = null)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        if (await Sql.ScalarAsync(connection, null,
            $"UPDATE {_support}.petitions SET closed = true, touched_at = now() WHERE id = $1 AND NOT closed AND ($2::bigint IS NULL OR assignee IS NULL OR assignee = $2) RETURNING owner_id",
            ct, id, staff) is not long owner) throw new ArgumentException("No such open petition.");
        Notify(owner, "OnClosePetition", new PyInt(id));
        return $"Petition {id} closed.";
    }

    private void Notify(long character, string name, params PyValue[] args)
    {
        foreach (var session in sessions.Snapshot().Where(s => s.CharacterId == character))
            session.SendNotification(name, "clientID", args);
    }

    private static int Rating(ServiceCall call, int index) => call.Arg(index) switch
    {
        PyInt { Value: >= 0 and <= 100 } value => (int)value.Value,
        PyLong { Value: >= 0 and <= 100 } value => (int)value.Value,
        _ => throw MachoErrors.Notice("Invalid rating score."),
    };

    private static PyInt Flag(bool flag) => new(flag ? 1 : 0);
    private static int Id(ServiceCall call) => JsSemantics.ToPositiveInteger(call.Arg(0)) is > 0 and <= int.MaxValue
        ? (int)JsSemantics.ToPositiveInteger(call.Arg(0)) : throw MachoErrors.Notice("Invalid ID.");
    private static string Text(ServiceCall call, int index) =>
        JsSemantics.StringValue(call.Arg(index)) is { } text && !string.IsNullOrWhiteSpace(text)
            ? text : throw MachoErrors.Notice("Text is required.");
}
