using Eve.Data;
using Eve.Services.Core;
using Npgsql;

namespace Eve.Host.Persistence;

/// <summary>Durable support inbox for the client's in-game report RPCs.</summary>
public sealed class PersistenceInGameReportStore(NpgsqlDataSource source, string schema = PersistenceInGameReportStore.DefaultSchema)
{
    public const string DefaultSchema = "support";

    private string Q(string sql) => Sql.In(Sql.CheckSchema(schema), sql);

    public static Task MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema,
        [new Migration("0001_ingame_reports", """
            CREATE TABLE ingame_reports (
                report_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                report_type text NOT NULL CHECK (report_type IN (
                    'inappropriate_language', 'offensive_mail', 'macro_use', 'questionable_transaction',
                    'inappropriate_character_name', 'exploit_abuse', 'gambling', 'other')),
                method_name text NOT NULL CHECK (method_name IN (
                    'report_inappropriate_language', 'report_offensive_mail', 'report_macro_use',
                    'report_questionable_transaction', 'report_inappropriate_character_name',
                    'report_exploit_abuse', 'report_gambling', 'report_other')),
                reporter_character_id bigint NOT NULL CHECK (reporter_character_id > 0),
                reporter_account_id bigint NULL CHECK (reporter_account_id IS NULL OR reporter_account_id > 0),
                target_character_id bigint NOT NULL CHECK (target_character_id > 0),
                comments text NOT NULL,
                chat_time text NULL,
                chat_channel text NULL,
                chat_content text NULL,
                received_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );
            CREATE INDEX ingame_reports_received_at_idx ON ingame_reports (received_at DESC, report_id DESC);
            """),
         new Migration("0002_support_inbox", """
            ALTER TABLE ingame_reports ADD COLUMN state text NOT NULL DEFAULT 'open' CHECK (state IN ('open', 'done'));
            CREATE TABLE petitions (
                id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                owner_id bigint NOT NULL,
                subject text NOT NULL,
                body text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                touched_at timestamptz NOT NULL DEFAULT now(),
                assignee bigint,
                closed boolean NOT NULL DEFAULT false,
                deleted boolean NOT NULL DEFAULT false,
                waiting boolean NOT NULL DEFAULT false
            );
            CREATE INDEX petitions_owner ON petitions (owner_id, id);
            CREATE TABLE petition_messages (
                id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                petition_id integer NOT NULL REFERENCES petitions,
                sender_id bigint,
                body text NOT NULL,
                staff boolean NOT NULL,
                comment boolean NOT NULL,
                unread boolean NOT NULL,
                sent_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX petition_messages_thread ON petition_messages (petition_id, id);
            """),
         new Migration("0003_petition_ratings", """
            ALTER TABLE petitions
                ADD COLUMN response_time_rating integer,
                ADD COLUMN helpfulness_rating integer,
                ADD COLUMN attitude_rating integer,
                ADD COLUMN rating_comment text,
                ADD COLUMN rating_datetime bigint;
            """),
         new Migration("0004_bot_reports", """
            ALTER TABLE ingame_reports DROP CONSTRAINT ingame_reports_method_name_check;
            ALTER TABLE ingame_reports ADD CHECK (method_name IN (
                'report_inappropriate_language', 'report_offensive_mail', 'report_macro_use',
                'report_questionable_transaction', 'report_inappropriate_character_name',
                'report_exploit_abuse', 'report_gambling', 'report_other', 'ReportBot'));
            """),
         new Migration("0005_isk_spam_reports", """
            ALTER TABLE ingame_reports DROP CONSTRAINT ingame_reports_method_name_check;
            ALTER TABLE ingame_reports DROP CONSTRAINT ingame_reports_report_type_check;
            ALTER TABLE ingame_reports ADD CHECK (method_name IN (
                'report_inappropriate_language', 'report_offensive_mail', 'report_macro_use',
                'report_questionable_transaction', 'report_inappropriate_character_name',
                'report_exploit_abuse', 'report_gambling', 'report_other', 'ReportBot', 'ReportISKSpammer'));
            ALTER TABLE ingame_reports ADD CHECK (report_type IN (
                'inappropriate_language', 'offensive_mail', 'macro_use', 'questionable_transaction',
                'inappropriate_character_name', 'exploit_abuse', 'gambling', 'other', 'isk_spam'));
            """)], cancellationToken);

    /// <summary>Stores the report once before the service acknowledges the client's submission.</summary>
    public async ValueTask SubmitAsync(InGameReportSubmission report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.ReporterCharacterId <= 0 || report.ReporterAccountId is <= 0 || report.TargetCharacterId <= 0 ||
            string.IsNullOrWhiteSpace(report.MethodName) || string.IsNullOrWhiteSpace(report.ReportType))
            throw new ArgumentException("Invalid in-game report identity or type.", nameof(report));

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("""
            INSERT INTO {schema}.ingame_reports (
                report_type, method_name, reporter_character_id, reporter_account_id, target_character_id,
                comments, chat_time, chat_channel, chat_content)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            """),
            report.ReportType, report.MethodName, report.ReporterCharacterId, report.ReporterAccountId,
            report.TargetCharacterId, report.Comments, report.ChatTime, report.ChatChannel, report.ChatContent);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
