using System.Data;
using System.Text;
using System.Text.Json;
using Eve.Characters;
using Eve.Data;
using Eve.Events;
using Eve.Sde;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;

namespace Eve.Corporations;

public sealed record CorporationWelcomeMail(string WelcomeMail,long? CharacterId,long? ChangeFiletime,bool Changed = false);

public sealed partial class CorporationStore
{
    private const int MaxRecruitmentAdRows = 5_000;
    public const string DefaultSchema = "corporations";
    public const decimal CorporationFoundingCost = 1599800m;
    public const decimal AllianceFoundingCost = 1000000000m;
    public const decimal WarDeclarationFeeIsk = 500_000_000m;
    private readonly Func<NpgsqlConnection,NpgsqlTransaction,long,long,long,long,bool,CancellationToken,Task>? _setBlueprintLock;
    private readonly NpgsqlDataSource _source;
    private readonly PgCharacterStore _characters;
    private readonly PgWalletStore _walletStore;
    private readonly WalletTransactions _wallets;
    private readonly EventBus? _events;
    private readonly PgSkillStore _skills;
    private readonly CorporationMemberLimitRules _memberLimitRules;
    private readonly string _schema;
    private readonly Func<long> _now;
    public AllianceAffiliationMutationCallback? AllianceAffiliationWriter { get; set; }

    public CorporationMemberAffiliationMutationCallback? CorporationMemberAffiliationWriter { get; set; }
    public Func<NpgsqlConnection, NpgsqlTransaction, Character, long, long, CancellationToken, Task>? CorporationMoveWriter { get; set; }
    public WarNegotiationStore WarNegotiations { get; }

    private const string CorpColumns = "id,name,ticker,ceo_id,creator_id,alliance_id,station_id,solar_system_id,tax_rate,lp_tax_rate,description,url,member_limit,is_npc,friendly_fire,created_ms,settings,deleted,ceo_roles_suspended";
    private const string MemberColumns = "character_id,corporation_id,started_ms,title,roles,grantable_roles,roles_hq,grantable_hq,roles_base,grantable_base,roles_other,grantable_other,base_id,title_mask,block_roles,account_key,division_id,squadron_id,role_stasis_ms";

    public CorporationStore(NpgsqlDataSource source, PgCharacterStore characters, PgWalletStore walletStore,
        WalletTransactions wallets, PgSkillStore skills, Func<long> now, string schema = DefaultSchema,
        Func<NpgsqlConnection,NpgsqlTransaction,long,long,long,long,bool,CancellationToken,Task>? setBlueprintLock = null,
        SdeReader? sde = null, EventBus? events = null)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        _source = source; _characters = characters; _walletStore = walletStore; _wallets = wallets; _skills = skills; _now = now; _schema = schema;
        WarNegotiations = new(source, schema);
        _setBlueprintLock = setBlueprintLock;
        _events = events;
        _memberLimitRules = new CorporationMemberLimitRules(sde ?? new SdeReader(source));
    }

    public static IReadOnlyList<Migration> MigrationSet() =>
    [
        .. Migrations.Embedded(typeof(CorporationStore).Assembly, "Migrations"),
        new Migration("004_invitation_ids", """
            ALTER TABLE applications ADD COLUMN invitation_id bigint;
            CREATE SEQUENCE invitation_ids AS bigint START WITH 1;
            UPDATE applications SET invitation_id=id WHERE status=8 AND NOT archived;
            SELECT setval('invitation_ids', COALESCE(MAX(id),1), MAX(id) IS NOT NULL) FROM applications;
            DROP INDEX applications_active;
            CREATE UNIQUE INDEX applications_active ON applications(corporation_id,character_id) WHERE NOT archived AND status <> 8;
            CREATE UNIQUE INDEX applications_invitation_id ON applications(invitation_id) WHERE invitation_id IS NOT NULL;
            """),
        new Migration("005_medal_award_occurrences", """
            ALTER TABLE medal_awards DROP CONSTRAINT medal_awards_pkey;
            ALTER TABLE medal_awards ADD COLUMN award_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY;
            CREATE INDEX medal_awards_medal_time ON medal_awards(medal_id,created_ms,award_id);
            CREATE INDEX medal_awards_character_time ON medal_awards(character_id,medal_id,award_id);
            """),
        new Migration("006_alliance_shares_votes", """
            ALTER TABLE corporations ADD COLUMN IF NOT EXISTS ceo_roles_suspended boolean NOT NULL DEFAULT false;

            ALTER TABLE alliances
                ADD COLUMN IF NOT EXISTS current_prime_hour smallint NOT NULL DEFAULT 0 CHECK (current_prime_hour BETWEEN 0 AND 23),
                ADD COLUMN IF NOT EXISTS new_prime_hour smallint NOT NULL DEFAULT 0 CHECK (new_prime_hour BETWEEN 0 AND 23),
                ADD COLUMN IF NOT EXISTS new_prime_hour_valid_after_filetime bigint NOT NULL DEFAULT 0 CHECK (new_prime_hour_valid_after_filetime >= 0),
                ADD COLUMN IF NOT EXISTS current_capital_system_id bigint CHECK (current_capital_system_id IS NULL OR current_capital_system_id > 0),
                ADD COLUMN IF NOT EXISTS new_capital_system_id bigint CHECK (new_capital_system_id IS NULL OR new_capital_system_id > 0),
                ADD COLUMN IF NOT EXISTS new_capital_system_valid_after_filetime bigint NOT NULL DEFAULT 0 CHECK (new_capital_system_valid_after_filetime >= 0);

            CREATE TABLE alliance_contacts (
                alliance_id bigint NOT NULL REFERENCES alliances(id) ON DELETE CASCADE,
                contact_id bigint NOT NULL CHECK (contact_id > 0),
                relationship_id integer NOT NULL CHECK (relationship_id BETWEEN -10 AND 10),
                label_mask bigint NOT NULL DEFAULT 0 CHECK (label_mask >= 0),
                PRIMARY KEY (alliance_id,contact_id)
            );
            CREATE INDEX alliance_contacts_by_contact ON alliance_contacts(contact_id);

            CREATE TABLE alliance_contact_labels (
                alliance_id bigint NOT NULL REFERENCES alliances(id) ON DELETE CASCADE,
                label_id smallint NOT NULL CHECK (label_id BETWEEN 1 AND 63),
                name text NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
                color integer NOT NULL CHECK (color BETWEEN 0 AND 16777215),
                PRIMARY KEY (alliance_id,label_id)
            );
            CREATE UNIQUE INDEX alliance_contact_labels_name ON alliance_contact_labels(alliance_id,lower(name));

            CREATE TABLE share_operation_receipts (
                operation_key text PRIMARY KEY CHECK (length(operation_key) > 0),
                request_fingerprint text NOT NULL,
                created_ms bigint NOT NULL
            );

            CREATE TABLE vote_shareholders (
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                shareholder_id bigint NOT NULL CHECK (shareholder_id > 0),
                shares bigint NOT NULL CHECK (shares > 0),
                PRIMARY KEY (corporation_id,shareholder_id)
            );
            INSERT INTO vote_shareholders(corporation_id,shareholder_id,shares)
            SELECT c.id,c.id,1000 FROM corporations c WHERE NOT c.is_npc AND NOT c.deleted AND NOT EXISTS(SELECT 1 FROM vote_shareholders s WHERE s.corporation_id=c.id)
            ON CONFLICT (corporation_id,shareholder_id) DO NOTHING;

            CREATE TABLE vote_cases (
                id bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                creator_id bigint NOT NULL CHECK (creator_id > 0),
                vote_case_text text NOT NULL,
                description text NOT NULL,
                vote_type integer NOT NULL CHECK (vote_type BETWEEN 0 AND 6),
                options_payload bytea NOT NULL,
                option_count integer NOT NULL CHECK (option_count BETWEEN 2 AND 50),
                parameter bigint,
                parameter1 bigint,
                parameter2 bigint,
                start_filetime bigint NOT NULL,
                end_filetime bigint NOT NULL CHECK (end_filetime > start_filetime),
                sanction_in_effect boolean NOT NULL DEFAULT false,
                sanction_expires_filetime bigint NOT NULL,
                sanctioned_by bigint,
                sanctioned_filetime bigint
            );
            CREATE INDEX vote_cases_corporation_end ON vote_cases(corporation_id,end_filetime,id);

            CREATE TABLE vote_ballots (
                vote_case_id bigint NOT NULL REFERENCES vote_cases(id) ON DELETE CASCADE,
                shareholder_id bigint NOT NULL CHECK (shareholder_id > 0),
                option_id bigint NOT NULL CHECK (option_id >= 0),
                voting_power bigint NOT NULL CHECK (voting_power > 0),
                created_ms bigint NOT NULL,
                PRIMARY KEY (vote_case_id,shareholder_id)
            );

            CREATE TABLE vote_case_resolutions (
                vote_case_id bigint PRIMARY KEY REFERENCES vote_cases(id) ON DELETE CASCADE,
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                winning_option_id bigint NOT NULL CHECK (winning_option_id >= 0),
                passed boolean NOT NULL,
                resolved_filetime bigint NOT NULL CHECK (resolved_filetime > 0)
            );

            CREATE TABLE vote_member_role_snapshots (
                vote_case_id bigint NOT NULL REFERENCES vote_cases(id) ON DELETE CASCADE,
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                character_id bigint NOT NULL CHECK (character_id > 0),
                prior_ceo_id bigint,
                roles bigint NOT NULL,
                grantable_roles bigint NOT NULL,
                roles_hq bigint NOT NULL,
                grantable_hq bigint NOT NULL,
                roles_base bigint NOT NULL,
                grantable_base bigint NOT NULL,
                roles_other bigint NOT NULL,
                grantable_other bigint NOT NULL,
                title_mask integer NOT NULL,
                role_stasis_ms bigint,
                PRIMARY KEY (vote_case_id,character_id)
            );
            """),
        new Migration("007_corporation_welcome_mail", """
            ALTER TABLE corporations ADD COLUMN welcome_mail text NOT NULL DEFAULT '';
            """),
        new Migration("008_corporation_recruitment_ads", """
            CREATE TABLE corporation_recruitment_ads (
                ad_id bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                channel_id bigint NOT NULL DEFAULT 0,
                type_mask bigint NOT NULL DEFAULT 0 CHECK (type_mask >= 0),
                lang_mask bigint NOT NULL DEFAULT 0 CHECK (lang_mask >= 0),
                description text NOT NULL DEFAULT '',
                title text NOT NULL DEFAULT '',
                create_filetime bigint NOT NULL CHECK (create_filetime > 0),
                expiry_filetime bigint NOT NULL CHECK (expiry_filetime >= create_filetime),
                hour_mask1 bigint NOT NULL DEFAULT 0 CHECK (hour_mask1 >= 0),
                min_sp bigint NOT NULL DEFAULT 0 CHECK (min_sp >= 0),
                other_mask bigint NOT NULL DEFAULT 0 CHECK (other_mask >= 0),
                recruiters bigint[] NOT NULL DEFAULT '{}',
                create_request_key text UNIQUE,
                create_request_fingerprint text
            );
            CREATE INDEX corporation_recruitment_ads_by_corp
                ON corporation_recruitment_ads(corporation_id,ad_id);
            CREATE INDEX corporation_recruitment_ads_by_expiry
                ON corporation_recruitment_ads(expiry_filetime);
            """),
        new Migration("009_corporation_social", """
            CREATE TABLE corporation_contacts (
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                contact_id bigint NOT NULL CHECK (contact_id > 0),
                relationship_id integer NOT NULL CHECK (relationship_id BETWEEN -10 AND 10),
                label_mask bigint NOT NULL DEFAULT 0 CHECK (label_mask >= 0),
                in_watchlist boolean NOT NULL DEFAULT false,
                PRIMARY KEY (corporation_id,contact_id)
            );
            CREATE INDEX corporation_contacts_by_contact ON corporation_contacts(contact_id);

            CREATE TABLE corporation_contact_labels (
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                label_id bigint NOT NULL CHECK (label_id BETWEEN 1 AND 4611686018427387904 AND (label_id & (label_id - 1)) = 0),
                name text NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
                color integer NOT NULL CHECK (color BETWEEN 0 AND 16777215),
                PRIMARY KEY (corporation_id,label_id)
            );
            CREATE UNIQUE INDEX corporation_contact_labels_name ON corporation_contact_labels(corporation_id,lower(name));

            CREATE TABLE corporation_contact_label_counters (
                corporation_id bigint PRIMARY KEY REFERENCES corporations(id) ON DELETE CASCADE,
                next_label_id bigint NOT NULL CHECK (next_label_id = 0 OR (next_label_id BETWEEN 1 AND 4611686018427387904 AND (next_label_id & (next_label_id - 1)) = 0))
            );

            CREATE TABLE corporation_bulletins (
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                bulletin_id bigint NOT NULL CHECK (bulletin_id > 0),
                create_character_id bigint NOT NULL CHECK (create_character_id > 0),
                create_filetime bigint NOT NULL CHECK (create_filetime > 0),
                edit_character_id bigint NOT NULL CHECK (edit_character_id > 0),
                edit_filetime bigint NOT NULL CHECK (edit_filetime > 0),
                title text NOT NULL,
                body text NOT NULL,
                sort_order integer NOT NULL CHECK (sort_order >= 0),
                PRIMARY KEY (corporation_id,bulletin_id)
            );
            CREATE INDEX corporation_bulletins_order ON corporation_bulletins(corporation_id,sort_order,bulletin_id);
            """),
        new Migration("010_corporation_war_bills", """
            CREATE TABLE corporation_bills (
                bill_id bigint GENERATED ALWAYS AS IDENTITY (START WITH 1000000000) PRIMARY KEY,
                bill_type_id integer NOT NULL,
                amount_isk numeric(38,2) NOT NULL CHECK (amount_isk > 0),
                interest numeric(38,2) NOT NULL DEFAULT 0 CHECK (interest >= 0),
                debtor_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                creditor_id bigint NOT NULL CHECK (creditor_id > 0),
                due_filetime bigint NOT NULL CHECK (due_filetime > 0),
                external_id bigint NOT NULL DEFAULT -1,
                external_id2 bigint NOT NULL DEFAULT -1,
                war_id bigint UNIQUE CHECK (war_id IS NULL OR war_id > 0),
                paid boolean NOT NULL DEFAULT false,
                paid_filetime bigint,
                paid_by_owner_id bigint,
                operation_key text NOT NULL UNIQUE CHECK (length(operation_key) > 0),
                request_fingerprint text NOT NULL
            );
            CREATE INDEX corporation_bills_debtor ON corporation_bills(debtor_id,due_filetime,bill_id);
            CREATE INDEX corporation_bills_creditor ON corporation_bills(creditor_id,due_filetime,bill_id);
            """),
        new Migration("011_alliance_registry_state", """
            ALTER TABLE alliance_employment ALTER COLUMN alliance_id DROP NOT NULL;
            CREATE TABLE alliance_departures (
                alliance_id bigint NOT NULL REFERENCES alliances(id) ON DELETE CASCADE,
                corporation_id bigint NOT NULL REFERENCES corporations(id) ON DELETE CASCADE,
                membership_started_ms bigint NOT NULL CHECK (membership_started_ms > 0),
                actor_id bigint NOT NULL CHECK (actor_id > 0),
                mode text NOT NULL CHECK (mode IN ('self-leave','executor-kick')),
                left_ms bigint NOT NULL CHECK (left_ms > 0),
                PRIMARY KEY (alliance_id,corporation_id,membership_started_ms)
            );
            CREATE INDEX alliance_departures_corporation
                ON alliance_departures(corporation_id,left_ms DESC);

            CREATE SEQUENCE alliance_bill_ids AS bigint START WITH 1000000000;
            SELECT setval('alliance_bill_ids',
                GREATEST(1000000000,COALESCE((SELECT MAX(bill_id)+1 FROM corporation_bills),1000000000)),
                false);
            ALTER TABLE corporation_bills ALTER COLUMN bill_id DROP IDENTITY;
            ALTER TABLE corporation_bills ALTER COLUMN bill_id SET DEFAULT nextval('alliance_bill_ids');

            CREATE TABLE alliance_bulletins (
                alliance_id bigint NOT NULL REFERENCES alliances(id) ON DELETE CASCADE,
                bulletin_id bigint NOT NULL CHECK (bulletin_id > 0),
                create_character_id bigint NOT NULL CHECK (create_character_id > 0),
                create_filetime bigint NOT NULL CHECK (create_filetime > 0),
                edit_character_id bigint NOT NULL CHECK (edit_character_id > 0),
                edit_filetime bigint NOT NULL CHECK (edit_filetime > 0),
                title text NOT NULL,
                body text NOT NULL,
                sort_order integer NOT NULL CHECK (sort_order >= 0),
                PRIMARY KEY (alliance_id,bulletin_id)
            );
            CREATE INDEX alliance_bulletins_order
                ON alliance_bulletins(alliance_id,sort_order,edit_filetime DESC,bulletin_id);

            CREATE TABLE alliance_bills (
                bill_id bigint PRIMARY KEY DEFAULT nextval('alliance_bill_ids'),
                bill_type_id integer NOT NULL,
                amount_isk numeric(38,2) NOT NULL CHECK (amount_isk > 0),
                interest numeric(38,2) NOT NULL DEFAULT 0 CHECK (interest >= 0),
                debtor_alliance_id bigint NOT NULL REFERENCES alliances(id) ON DELETE CASCADE,
                creditor_id bigint NOT NULL CHECK (creditor_id > 0),
                due_filetime bigint NOT NULL CHECK (due_filetime > 0),
                external_id bigint NOT NULL DEFAULT -1,
                external_id2 bigint NOT NULL DEFAULT -1,
                war_id bigint UNIQUE CHECK (war_id IS NULL OR war_id > 0),
                paid boolean NOT NULL DEFAULT false,
                paid_filetime bigint,
                paid_by_owner_id bigint,
                operation_key text NOT NULL UNIQUE CHECK (length(operation_key) > 0),
                request_fingerprint text NOT NULL
            );
            CREATE INDEX alliance_bills_debtor
                ON alliance_bills(debtor_alliance_id,due_filetime,bill_id);
            CREATE INDEX alliance_bills_creditor
                ON alliance_bills(creditor_id,due_filetime,bill_id);
            """),
                new Migration("012_alliance_bill_lifecycle", """
                    ALTER TABLE corporation_bills
                        ADD COLUMN processing_status text CHECK (
                            processing_status IS NULL OR processing_status IN ('renewed','defaulted','inactive','orphaned','superseded')
                        );
                    ALTER TABLE corporation_bills
                        ADD COLUMN renewed_bill_id bigint UNIQUE REFERENCES corporation_bills(bill_id);
                    ALTER TABLE alliance_bills
                        ADD COLUMN processing_status text CHECK (
                            processing_status IS NULL OR processing_status IN ('renewed','defaulted','inactive','orphaned','superseded')
                        );
                    ALTER TABLE alliance_bills
                        ADD COLUMN renewed_bill_id bigint UNIQUE REFERENCES alliance_bills(bill_id);
                    CREATE INDEX corporation_bills_due
                        ON corporation_bills(bill_type_id,due_filetime,bill_id)
                        WHERE processing_status IS NULL;
                    CREATE INDEX alliance_bills_due
                        ON alliance_bills(bill_type_id,due_filetime,bill_id)
                        WHERE processing_status IS NULL;
                """),
                new Migration("013_item_locks", """
                    CREATE TABLE item_locks (
                        item_id bigint PRIMARY KEY,
                        corporation_id bigint NOT NULL,
                        type_id integer NOT NULL,
                        location_id bigint NOT NULL,
                        locked_filetime bigint NOT NULL
                    );
                    CREATE INDEX item_locks_location
                        ON item_locks(corporation_id,location_id,item_id);
                """),
                new Migration("014_nullable_contact_label_colors", """
                    ALTER TABLE corporation_contact_labels ALTER COLUMN color DROP NOT NULL;
                    ALTER TABLE alliance_contact_labels ALTER COLUMN color DROP NOT NULL;
                """),
                new Migration("015_skill_based_member_limits", """
                    ALTER TABLE corporations DROP CONSTRAINT corporations_member_limit_check;
                    ALTER TABLE corporations ADD CONSTRAINT corporations_member_limit_check CHECK (
                        (is_npc AND member_limit = -1) OR (NOT is_npc AND member_limit >= 0)
                    );
                """),
                new Migration("016_war_negotiations", """
                    CREATE TABLE war_negotiations (
                        war_negotiation_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                        war_id bigint NOT NULL CHECK (war_id > 0),
                        war_negotiation_type_id smallint NOT NULL CHECK (war_negotiation_type_id IN (0,2)),
                        owner_id1 bigint NOT NULL CHECK (owner_id1 > 0),
                        owner_id2 bigint NOT NULL CHECK (owner_id2 > 0),
                        declared_by_id bigint NOT NULL CHECK (declared_by_id > 0),
                        against_id bigint NOT NULL CHECK (against_id > 0),
                        isk_value numeric(38,2) NOT NULL CHECK (isk_value >= 0),
                        owner_id1_account_key integer NOT NULL CHECK (owner_id1_account_key BETWEEN 1000 AND 1006),
                        description text NOT NULL,
                        negotiation_state smallint NOT NULL DEFAULT 0 CHECK (negotiation_state BETWEEN 0 AND 3),
                        created_by_character_id bigint NOT NULL CHECK (created_by_character_id > 0),
                        created_date_time bigint NOT NULL CHECK (created_date_time > 0),
                        time_accepted bigint,
                        time_declined bigint,
                        time_retracted bigint
                    );
                    CREATE INDEX war_negotiations_pending_owner1 ON war_negotiations(owner_id1,war_negotiation_id DESC) WHERE negotiation_state=0;
                    CREATE INDEX war_negotiations_pending_owner2 ON war_negotiations(owner_id2,war_negotiation_id DESC) WHERE negotiation_state=0;
                    CREATE INDEX war_negotiations_pending_declared ON war_negotiations(declared_by_id,war_negotiation_id DESC) WHERE negotiation_state=0;
                    CREATE INDEX war_negotiations_pending_against ON war_negotiations(against_id,war_negotiation_id DESC) WHERE negotiation_state=0;
                """),
                new Migration("017_peace_treaties", """
                    CREATE TABLE peace_treaties (
                        peace_treaty_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                        war_id bigint NOT NULL CHECK (war_id > 0),
                        owner_id bigint NOT NULL CHECK (owner_id > 0),
                        other_owner_id bigint NOT NULL CHECK (other_owner_id > 0),
                        peace_reason smallint NOT NULL,
                        created_date_time bigint NOT NULL,
                        expiry_date_time bigint NOT NULL,
                        UNIQUE(war_id,owner_id,other_owner_id,peace_reason)
                    );
                    CREATE INDEX peace_treaties_owner_expiry ON peace_treaties(owner_id,expiry_date_time,peace_treaty_id DESC);
                    CREATE INDEX peace_treaties_other_expiry ON peace_treaties(other_owner_id,expiry_date_time,peace_treaty_id DESC);
                """),
                new Migration("018_medal_award_visibility", """
                    UPDATE medal_awards a
                    SET status = CASE
                        WHEN (m.data->>'status') ~ '^[1-3]$' THEN (m.data->>'status')::integer
                        ELSE 3
                    END
                    FROM medals m
                    WHERE m.id=a.medal_id;
                    UPDATE medals
                    SET data=jsonb_set(
                        CASE WHEN jsonb_typeof(data)='object' THEN data ELSE '{}'::jsonb END,
                        '{status}',to_jsonb(3),true);
                    ALTER TABLE medal_awards ALTER COLUMN status SET DEFAULT 3;
                    ALTER TABLE medal_awards ADD CONSTRAINT medal_awards_status_check CHECK (status BETWEEN 1 AND 3);
                """),
                new Migration("019_character_bills", """
                    CREATE TABLE character_bills (
                        bill_id bigint PRIMARY KEY DEFAULT nextval('alliance_bill_ids'),
                        bill_type_id integer NOT NULL CHECK (bill_type_id > 0),
                        amount_isk numeric(38,2) NOT NULL CHECK (amount_isk > 0),
                        interest numeric(38,2) NOT NULL DEFAULT 0 CHECK (interest >= 0),
                        debtor_character_id bigint NOT NULL CHECK (debtor_character_id > 0),
                        creditor_id bigint NOT NULL CHECK (creditor_id > 0),
                        due_filetime bigint NOT NULL CHECK (due_filetime > 0),
                        external_id bigint NOT NULL DEFAULT -1,
                        external_id2 bigint NOT NULL DEFAULT -1,
                        paid boolean NOT NULL DEFAULT false,
                        paid_filetime bigint,
                        paid_by_owner_id bigint,
                        operation_key text NOT NULL UNIQUE CHECK (length(operation_key) > 0),
                        request_fingerprint text NOT NULL
                    );
                    CREATE INDEX character_bills_debtor ON character_bills(debtor_character_id,due_filetime,bill_id);
                """),
                new Migration("020_alliance_contact_label_masks", """
                    ALTER TABLE alliance_contact_labels DROP CONSTRAINT alliance_contact_labels_label_id_check;
                    ALTER TABLE alliance_contact_labels ALTER COLUMN label_id TYPE bigint;
                    UPDATE alliance_contact_labels SET label_id = -label_id;
                    UPDATE alliance_contact_labels
                    SET label_id = 1::bigint << ((-label_id - 1)::integer);
                    ALTER TABLE alliance_contact_labels ADD CONSTRAINT alliance_contact_labels_label_id_mask_check
                        CHECK (label_id BETWEEN 1 AND 4611686018427387904 AND (label_id & (label_id - 1)) = 0);
                """),
        new Migration("021_corporation_welcome_mail_metadata", """
            ALTER TABLE corporations
                ADD COLUMN welcome_mail_character_id bigint,
                ADD COLUMN welcome_mail_change_filetime bigint;
            """),
        new Migration("022_vote_resolution_details", """
            ALTER TABLE vote_case_resolutions ADD COLUMN option_weights numeric[];
            ALTER TABLE vote_cases ADD COLUMN sanction_rescinded_filetime bigint;

            WITH current_locks AS (
                SELECT DISTINCT ON (l.item_id) v.id
                FROM item_locks l
                JOIN vote_cases v ON v.corporation_id=l.corporation_id AND v.parameter=l.item_id
                    AND v.vote_type=5 AND v.start_filetime<=l.locked_filetime
                ORDER BY l.item_id,v.id DESC
            )
            UPDATE vote_cases v
            SET sanction_in_effect=true,sanctioned_filetime=r.resolved_filetime
            FROM current_locks l JOIN vote_case_resolutions r ON r.vote_case_id=l.id
            WHERE v.id=l.id AND r.passed AND r.winning_option_id=0;
            """),
        new Migration("023_fractional_contact_standings", """
            ALTER TABLE corporation_contacts ALTER COLUMN relationship_id TYPE double precision;
            ALTER TABLE alliance_contacts ALTER COLUMN relationship_id TYPE double precision;
            """),
        new Migration("024_corporation_projects", """
            CREATE TABLE projects (
                id uuid PRIMARY KEY,
                corporation_id bigint NOT NULL REFERENCES corporations(id),
                creator_id bigint NOT NULL,
                request_id uuid NOT NULL,
                created_ms bigint NOT NULL,
                due_ms bigint,
                finished_ms bigint,
                name text NOT NULL,
                description text NOT NULL,
                career integer NOT NULL,
                configuration bytea NOT NULL,
                manual boolean NOT NULL,
                target bigint NOT NULL CHECK (target > 0),
                member_limit bigint,
                contribution_limit bigint,
                multiplier double precision,
                progress bigint NOT NULL DEFAULT 0 CHECK (progress BETWEEN 0 AND target),
                state integer NOT NULL DEFAULT 1 CHECK (state BETWEEN 1 AND 5),
                account_key integer NOT NULL,
                unit_isk numeric(20,2) NOT NULL CHECK (unit_isk >= 0),
                UNIQUE (corporation_id, creator_id, request_id)
            );
            CREATE INDEX projects_by_owner ON projects(corporation_id, state, created_ms);
            CREATE TABLE project_contributors (
                project_id uuid NOT NULL REFERENCES projects(id),
                character_id bigint NOT NULL,
                progress bigint NOT NULL CHECK (progress > 0),
                redeemed bigint NOT NULL DEFAULT 0 CHECK (redeemed BETWEEN 0 AND progress),
                contributed_ms bigint NOT NULL,
                PRIMARY KEY (project_id, character_id)
            );
            CREATE INDEX projects_by_contributor ON project_contributors(character_id, project_id);
            CREATE TABLE project_redemptions (
                character_id bigint NOT NULL,
                request_id uuid NOT NULL,
                project_id uuid,
                PRIMARY KEY (character_id, request_id)
            );
            CREATE TABLE project_signatures (
                project_id uuid NOT NULL REFERENCES projects(id),
                character_id bigint NOT NULL,
                signature text NOT NULL,
                PRIMARY KEY (project_id, character_id, signature)
            );
            """),
        new Migration("025_freelance_projects", """
            ALTER TABLE projects ADD COLUMN freelance jsonb;
            CREATE TABLE project_broadcasts (
                project_id uuid NOT NULL REFERENCES projects(id),
                system_id bigint NOT NULL,
                PRIMARY KEY (system_id,project_id)
            );
            CREATE TABLE project_deliveries (
                character_id bigint NOT NULL,
                request_id uuid NOT NULL,
                project_id uuid NOT NULL REFERENCES projects(id),
                item_id bigint NOT NULL,
                quantity bigint NOT NULL CHECK (quantity > 0),
                station_id bigint NOT NULL,
                source_id bigint NOT NULL,
                source_flag bigint NOT NULL,
                PRIMARY KEY (character_id,request_id)
            );
            CREATE TABLE project_participants (
                project_id uuid NOT NULL REFERENCES projects(id),
                character_id bigint NOT NULL,
                state integer NOT NULL CHECK (state BETWEEN 1 AND 3),
                changed_ms bigint NOT NULL,
                PRIMARY KEY (project_id,character_id)
            );
            CREATE INDEX participant_commitments ON project_participants(character_id,project_id) WHERE state=1;
            """),
        new Migration("026_freelance_delivery_item_change", """
            ALTER TABLE project_deliveries ADD COLUMN item_type_id integer, ADD COLUMN previous_quantity bigint;
            """),
        // Archived applications predating invitation IDs cannot be reliably distinguished from invitations.
        new Migration("027_member_audit", """
            ALTER TABLE applications ADD COLUMN submitted_by_applicant boolean NOT NULL DEFAULT false;
            UPDATE applications SET submitted_by_applicant=true
                WHERE NOT archived AND invitation_id IS NULL AND status IN (0,1,5,6);

            CREATE TABLE ceo_transitions (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                corporation_id bigint NOT NULL REFERENCES corporations(id),
                former_ceo_id bigint NOT NULL,
                new_ceo_id bigint NOT NULL CHECK (new_ceo_id <> former_ceo_id),
                changed_ms bigint NOT NULL
            );
            CREATE INDEX ceo_transitions_former ON ceo_transitions(corporation_id, former_ceo_id, changed_ms);
            CREATE INDEX ceo_transitions_new ON ceo_transitions(corporation_id, new_ceo_id, changed_ms);
            """),
    ];
    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);
    internal static string Key(string name) => name.Normalize(NormalizationForm.FormC).Trim().ToLowerInvariant();
    private static JsonElement Json(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }

    private static Corporation ReadCorporation(NpgsqlDataReader r) => new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetInt64(3),r.GetInt64(4),
        r.IsDBNull(5) ? null : r.GetInt64(5),r.GetInt64(6),r.GetInt32(7),r.GetDecimal(8),r.GetDecimal(9),r.GetString(10),r.GetString(11),
        r.GetInt32(12),r.GetBoolean(13),r.GetBoolean(14),r.GetInt64(15),Json(r.GetString(16)),r.GetBoolean(17),r.GetBoolean(18));
    private static Member ReadMember(NpgsqlDataReader r) => new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),
        new RoleMasks(r.GetInt64(4),r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.GetInt64(9),r.GetInt64(10),r.GetInt64(11)),
        r.IsDBNull(12) ? null : r.GetInt64(12),r.GetInt32(13),r.GetBoolean(14),r.GetInt32(15),r.GetInt32(16),r.GetInt32(17),r.IsDBNull(18) ? null : r.GetInt64(18));

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params object?[] parameters)
    {
        var command = new NpgsqlCommand(sql,connection,transaction);
        foreach (var value in parameters) command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        return command;
    }

    private async Task<T> WriteAsync<T>(Func<NpgsqlConnection,NpgsqlTransaction,Task<T>> action, CancellationToken token,
        IsolationLevel isolationLevel = IsolationLevel.Serializable)
    {
        for (var attempt = 0; ; attempt++)
        {
            var lockChanges = new List<ItemLockChange>();
            var voteResolutions = new List<VoteResolution>();
            T result;
            await using (var connection = await _source.OpenConnectionAsync(token))
            await using (var transaction = await connection.BeginTransactionAsync(isolationLevel,token))
            {
                PendingItemLockChanges.Value = lockChanges;
                PendingVoteResolutions.Value = voteResolutions;
                try
                {
                    result = await action(connection,transaction);
                    await transaction.CommitAsync(token);
                }
                catch (PostgresException error) when (attempt < 3 && error.SqlState is "40001" or "40P01")
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await Task.Delay(5 * (attempt + 1),token);
                    continue;
                }
                finally
                {
                    PendingItemLockChanges.Value = null;
                    PendingVoteResolutions.Value = null;
                }
            }
            NotifyItemLockChanges(lockChanges);
            foreach (var (corporationId,voteCaseId,leadership) in voteResolutions)
            {
                if (leadership is not null && CeoVoteResolved is { } handlers)
                    foreach (Func<long,CeoVoteChange,Task> notify in handlers.GetInvocationList())
                        await notify(corporationId,leadership);
                VoteCaseResolved?.Invoke(corporationId,voteCaseId);
            }
            return result;
        }
    }

    public async Task<Corporation?> GetAsync(long id, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        return await GetAsync(connection,null,id,false,token);
    }
    /// <summary>Locks the corporation row within the caller's transaction for membership-sensitive decisions.</summary>
    public Task<Corporation?> GetForUpdateAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,long id,CancellationToken token = default) =>
        GetAsync(connection,transaction,id,true,token);

    private async Task<Corporation?> GetAsync(NpgsqlConnection connection,NpgsqlTransaction? tx,long id,bool locked,CancellationToken token)
    {
        await using var command = Command(connection,tx,$"SELECT {CorpColumns} FROM {_schema}.corporations WHERE id=$1" + (locked ? " FOR UPDATE" : ""),id);
        await using var r = await command.ExecuteReaderAsync(token);
        return await r.ReadAsync(token) ? ReadCorporation(r) : null;
    }
    public async Task<IReadOnlyList<Corporation>> GetManyAsync(IEnumerable<long> ids,CancellationToken token = default)
    {
        await using var command = _source.CreateCommand($"SELECT {CorpColumns} FROM {_schema}.corporations WHERE id=ANY($1) ORDER BY id");
        command.Parameters.Add(new NpgsqlParameter { Value = ids.Distinct().ToArray() });
        var result = new List<Corporation>();
        await using var r = await command.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add(ReadCorporation(r));
        return result;
    }

    public async Task<IReadOnlyList<Corporation>> AllAsync(CancellationToken token = default)
    {
        await using var command = _source.CreateCommand($"SELECT {CorpColumns} FROM {_schema}.corporations WHERE deleted=FALSE ORDER BY id");
        var result = new List<Corporation>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) result.Add(ReadCorporation(reader));
        return result;
    }

    public async Task<IReadOnlyList<(long Id, string Name, string Ticker, bool IsNpc)>> NamesAsync(CancellationToken token = default)
    {
        await using var command = _source.CreateCommand($"SELECT id,name,ticker,is_npc FROM {_schema}.corporations WHERE deleted=FALSE ORDER BY id");
        var result = new List<(long Id, string Name, string Ticker, bool IsNpc)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            result.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
        return result;
    }

    public async Task<Member?> MemberAsync(long character,CancellationToken token = default)
    {
        await using var command = _source.CreateCommand($"SELECT {MemberColumns} FROM {_schema}.members WHERE character_id=$1");
        command.Parameters.Add(new NpgsqlParameter { Value = character });
        await using var r = await command.ExecuteReaderAsync(token);
        if (await r.ReadAsync(token)) return ReadMember(r);
        var c = await _characters.GetAsync(character,token);
        return c is not null && await GetAsync(c.CorporationId,token) is { IsNpc:true } ? NpcMember(c) : null;
    }
    public async Task<IReadOnlyList<Member>> MembersAsync(long corporation,CancellationToken token = default)
    {
        if (await GetAsync(corporation,token) is { IsNpc:true })
            return (await _characters.ForCorporationAsync(corporation,token)).Select(NpcMember).ToArray();
        await using var command = _source.CreateCommand($"SELECT {MemberColumns} FROM {_schema}.members WHERE corporation_id=$1 ORDER BY character_id");
        command.Parameters.Add(new NpgsqlParameter { Value = corporation });
        var result = new List<Member>();
        await using var r = await command.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add(ReadMember(r));
        return result;
    }

    public async Task<IReadOnlyList<(long Id,string Name,int TypeId,int Gender)>> MemberOwnersAsync(
        Corporation corporation,CancellationToken token)
    {
        if (corporation.IsNpc) return await _characters.CorporationOwnersAsync(corporation.Id,null,token);
        await using var command = _source.CreateCommand($"SELECT character_id FROM {_schema}.members WHERE corporation_id=$1 ORDER BY character_id");
        command.Parameters.AddWithValue(corporation.Id);
        var ids = new List<long>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) ids.Add(reader.GetInt64(0));
        return await _characters.CorporationOwnersAsync(corporation.Id,ids.ToArray(),token);
    }

    public async Task<(IReadOnlyList<(Member Member,string Name)> Rows,long Total)> MemberPageAsync(
        Corporation corporation,long offset,int limit,CancellationToken token)
    {
        if (corporation.IsNpc)
        {
            var (characters,total) = await _characters.CorporationPageAsync(corporation.Id,offset,limit,token);
            return (characters.Select(c => (NpcMember(c),c.Name)).ToArray(),total);
        }
        await using var command = _source.CreateCommand($"""
            SELECT page.*, totals.total FROM
              (SELECT count(*) AS total FROM {_schema}.members WHERE corporation_id=$1) totals
            LEFT JOIN (SELECT {MemberColumns} FROM {_schema}.members WHERE corporation_id=$1
                       ORDER BY character_id LIMIT $2 OFFSET $3) page ON true ORDER BY page.character_id
            """);
        command.Parameters.AddWithValue(corporation.Id);
        command.Parameters.AddWithValue(limit);
        command.Parameters.AddWithValue(offset);
        var members = new List<Member>();
        long count = 0;
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                count = reader.GetInt64(reader.FieldCount-1);
                if (!reader.IsDBNull(0)) members.Add(ReadMember(reader));
            }
        var names = (await _characters.GetManyAsync(members.Select(m => m.CharacterId),token)).ToDictionary(c => c.Id,c => c.Name);
        return (members.Select(m => (m,names[m.CharacterId])).ToArray(),count);
    }

    public async Task<IReadOnlyList<Member>> MembersByIdsAsync(long corporation, IReadOnlyCollection<long> characterIds, CancellationToken token = default)
    {
        if (characterIds.Count == 0) return [];
        if (await GetAsync(corporation, token) is { IsNpc: true })
            return (await _characters.ForCorporationByIdsAsync(corporation, characterIds, token)).Select(NpcMember).ToArray();
        var result = new List<Member>();
        await using var command = _source.CreateCommand($"SELECT {MemberColumns} FROM {_schema}.members WHERE corporation_id=$1 AND character_id=ANY($2)");
        command.Parameters.AddWithValue(corporation);
        command.Parameters.AddWithValue(characterIds.Distinct().ToArray());
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) result.Add(ReadMember(reader));
        return result;
    }

    public async Task<IReadOnlyList<Employment>> EmploymentAsync(long character,CancellationToken token = default)
    {
        await using var command = _source.CreateCommand($"SELECT id,character_id,corporation_id,started_ms,ended_ms,deleted FROM {_schema}.employment WHERE character_id=$1 ORDER BY started_ms DESC,id DESC");
        command.Parameters.Add(new NpgsqlParameter { Value = character });
        return await ReadEmploymentAsync(command,token);
    }

    public enum MemberAuditKind
    {
        Applied,
        Joined,
        Left,
        BecameCeo,
        LeftCeo,
    }

    public async Task<IReadOnlyList<(long SourceId, long TimeMs, MemberAuditKind Kind)>> MemberAuditEventsAsync(
        long corporation, long character, long fromMs, long toMs, int limit, CancellationToken token = default)
    {
        await using var command = _source.CreateCommand($"""
            SELECT source_id, time_ms, kind
            FROM (
                SELECT id AS source_id, transition.time_ms, transition.kind
                FROM {_schema}.employment
                CROSS JOIN LATERAL (VALUES
                    (started_ms, {(int)MemberAuditKind.Joined}), (ended_ms, {(int)MemberAuditKind.Left})
                ) AS transition(time_ms, kind)
                WHERE corporation_id=$1 AND character_id=$2
                UNION ALL
                SELECT id, created_ms, {(int)MemberAuditKind.Applied}
                FROM {_schema}.applications
                WHERE corporation_id=$1 AND character_id=$2 AND submitted_by_applicant
                UNION ALL
                SELECT id, changed_ms, {(int)MemberAuditKind.BecameCeo}
                FROM {_schema}.ceo_transitions
                WHERE corporation_id=$1 AND new_ceo_id=$2
                UNION ALL
                SELECT id, changed_ms, {(int)MemberAuditKind.LeftCeo}
                FROM {_schema}.ceo_transitions
                WHERE corporation_id=$1 AND former_ceo_id=$2
            ) AS audit
            WHERE time_ms >= $3 AND time_ms < $4
            ORDER BY time_ms DESC, kind DESC, source_id DESC
            LIMIT $5
            """);
        command.Parameters.AddWithValue(corporation);
        command.Parameters.AddWithValue(character);
        command.Parameters.AddWithValue(fromMs);
        command.Parameters.AddWithValue(toMs);
        command.Parameters.AddWithValue(limit);
        var events = new List<(long SourceId, long TimeMs, MemberAuditKind Kind)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            events.Add((reader.GetInt64(0), reader.GetInt64(1), (MemberAuditKind)reader.GetInt32(2)));
        return events;
    }

    private static async Task<IReadOnlyList<Employment>> ReadEmploymentAsync(NpgsqlCommand command,CancellationToken token)
    {
        var result = new List<Employment>();
        await using var r = await command.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add(new Employment(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3),r.IsDBNull(4) ? null : r.GetInt64(4),r.GetBoolean(5)));
        return result;
    }

    public async Task<WalletAccount> WalletAccountAsync(long characterId,int accountKey,bool requireTake,CancellationToken token = default)
    {
        if (accountKey is < 1000 or > 1006) throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var character = await _characters.GetAsync(characterId,token);
        var corp = character is null ? null : await GetAsync(character.CorporationId,token);
        var member = await MemberAsync(characterId,token);
        if (corp is null || corp.IsNpc || corp.Deleted || member?.CorporationId != corp.Id) throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var roles = CorporationRoles.Session(corp,member,character!.StationId,await TitlesAsync(corp.Id,token)).AtAll;
        var canTake = (roles & CorporationRoles.Director) != 0 || (roles & CorporationRoles.WalletTakeRole(accountKey)) != 0;
        if (!canTake && (requireTake || (roles & (CorporationRoles.Accountant | CorporationRoles.JuniorAccountant)) == 0))
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        return new WalletAccount(corp.Id,accountKey);
    }

    public Task<WalletSettlement> TransferWalletAsync(long characterId, WalletAccount expectedSource, WalletAccount destination,
        decimal amount, int refTypeId, string reason, long timeMs, string operationKey, string reference, CancellationToken token = default) =>
        WriteAsync(async (connection, transaction) =>
        {
            var character = await _characters.LockAndGetAsync(connection, transaction, characterId, token)
                ?? throw new CorporationError("CORPORATION_ACCESS_DENIED");
            var corp = await GetAsync(connection, transaction, character.CorporationId, locked: true, token)
                ?? throw new CorporationError("CORPORATION_ACCESS_DENIED");
            var member = await MemberAsync(connection, transaction, characterId, token, locked: true);
            if (corp.IsNpc || corp.Deleted || member?.CorporationId != corp.Id || corp.Id != expectedSource.OwnerId)
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            var roles = CorporationRoles.Session(corp, member, character.StationId, await TitlesAsync(connection, transaction, corp.Id, token));
            if (!CorporationRoles.CanTakeWalletDivision(roles, expectedSource.AccountKey))
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            return await _wallets.TransferAsync(connection, transaction, expectedSource, destination, amount, refTypeId,
                reason, timeMs, operationKey, reference, token);
        }, token);

    /// <summary>
    /// Directors, accountants, and junior accountants can read every wallet division; other members need the selected division's Account Take role.
    /// An omitted division therefore requires one of the accountant roles. This check is read-only.
    /// </summary>
    public async Task<bool> CanReadWalletDivisionAsync(long characterId,int? accountKey,CancellationToken token = default)
    {
        var character = await _characters.GetAsync(characterId,token);
        var corp = character is null ? null : await GetAsync(character.CorporationId,token);
        var member = await MemberAsync(characterId,token);
        if (corp is null || corp.IsNpc || corp.Deleted || member?.CorporationId != corp.Id) return false;
        var roles = CorporationRoles.Session(corp,member,character!.StationId,await TitlesAsync(corp.Id,token)).AtAll;
        return CorporationRoles.CanReadWalletDivision(roles, accountKey);
    }

    public async Task<bool> CanReadCorporationMarketOrdersAsync(long characterId,CancellationToken token = default)
    {
        var character = await _characters.GetAsync(characterId,token);
        var corp = character is null ? null : await GetAsync(character.CorporationId,token);
        var member = await MemberAsync(characterId,token);
        if (corp is null || corp.IsNpc || corp.Deleted || member?.CorporationId != corp.Id) return false;
        var roles = CorporationRoles.Session(corp,member,character!.StationId,await TitlesAsync(corp.Id,token)).AtAll;
        return (roles & CorporationRoles.Accountant) != 0;
    }

    /// <summary>The market's Trader authority, read under the same transaction as custody and wallet settlement.</summary>
    public async Task<(WalletAccount Wallet,SessionRoles Roles)> MarketAuthorityAsync(NpgsqlConnection connection,NpgsqlTransaction tx,
        long actor,int? accountKey,long stationId,CancellationToken token = default,bool requireWalletTake = false)
    {
        var character = await _characters.LockAndGetAsync(connection,tx,actor,token) ?? throw new CorporationError("CHARACTER_NOT_FOUND");
        Corporation? corp;
        await using (var command = Command(connection,tx,$"SELECT {CorpColumns} FROM {_schema}.corporations WHERE id=$1 FOR SHARE",character.CorporationId))
        await using (var r = await command.ExecuteReaderAsync(token))
            corp = await r.ReadAsync(token) ? ReadCorporation(r) : null;
        var member = await MemberAsync(connection,tx,actor,token,locked:true);
        if (corp is null || corp.IsNpc || corp.Deleted || member?.CorporationId != corp.Id) throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var roles = CorporationRoles.Session(corp,member,stationId,await TitlesAsync(connection,tx,corp.Id,token));
        if ((roles.AtAll & CorporationRoles.Trader) == 0) throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var key = accountKey ?? member.AccountKey;
        if (key is < 1000 or > 1006 || requireWalletTake && !CorporationRoles.CanTakeWalletDivision(roles,key))
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        return (new WalletAccount(corp.Id,key),roles);
    }

    private static string TickerFromName(string name) =>
        new(name.ToUpperInvariant().Where(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9').Take(5).ToArray());

    public async Task<string?> SuggestTickerAsync(string name, CancellationToken token)
    {
        var ticker = TickerFromName(name.Normalize(NormalizationForm.FormC));
        if (ticker.Length == 0) return null;
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection,null,
            $"SELECT 1 FROM {_schema}.owner_names WHERE ticker_key=$1 AND NOT deleted LIMIT 1",Key(ticker));
        return await command.ExecuteScalarAsync(token) is null ? ticker : null;
    }

    private static void ValidateTaxRates(decimal taxRate,decimal loyaltyPointTaxRate)
    {
        if (taxRate is < 0m or > 1m || loyaltyPointTaxRate is < 0m or > 1m)
            throw new CorporationError("CORPORATION_TAX_RATE_INVALID");
    }

    public async Task<Corporation> CreateAsync(long founder,NewCorporation request,string operationKey,CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        ValidateTaxRates(request.TaxRate,request.LoyaltyPointTaxRate);
        var name = request.Name.Normalize(NormalizationForm.FormC).Trim();
        var ticker = request.Ticker.Normalize(NormalizationForm.FormC).Trim();
        if (name.Length == 0) throw new CorporationError("CORPORATION_NAME_REQUIRED");
        if (ticker.Length == 0) ticker = TickerFromName(name);
        if (ticker.Length == 0) ticker = "CORP";
        var settings = request.Settings.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? new Dictionary<string,object?>()
            : JsonSerializer.Deserialize<Dictionary<string,object?>>(request.Settings.GetRawText())!;
        settings.TryAdd("shape1",419);
        settings["applicationsEnabled"] = request.ApplicationsEnabled;
        var settingsText = JsonSerializer.Serialize(settings);
        decimal? balance = null;
        var corporation = await WriteAsync(async (connection,tx) =>
        {
            var character = await _characters.LockAndGetAsync(connection,tx,founder,token) ?? throw new CorporationError("CHARACTER_NOT_FOUND");
            await using (var prior = Command(connection,tx,$"SELECT {CorpColumns}, settings=$2::jsonb AS settings_match FROM {_schema}.corporations WHERE founding_key=$1",operationKey,settingsText))
            await using (var r = await prior.ExecuteReaderAsync(token))
            {
                if (await r.ReadAsync(token))
                {
                    var existing = ReadCorporation(r);
                    if (existing.CreatorId != founder || existing.Name != name || existing.Ticker != ticker || existing.Description != request.Description
                        || existing.Url != request.Url || existing.TaxRate != request.TaxRate || existing.LoyaltyPointTaxRate != request.LoyaltyPointTaxRate
                        || existing.FriendlyFire != request.FriendlyFire || !r.GetBoolean(r.GetOrdinal("settings_match")))
                        throw new CorporationError("FOUNDING_OPERATION_CONFLICT");
                    return existing;
                }
            }
            var founderSkills = await _skills.ForCharacterAsync(connection,tx,founder,token);
            if (!await _memberLimitRules.CanFoundCorporationAsync(founderSkills,token))
                throw new CorporationError("CORPORATION_MANAGEMENT_SKILL_REQUIRED");
            var memberLimit = await _memberLimitRules.MemberLimitAsync(founderSkills,token);
            await using (var npcTicker = Command(connection,tx,$"SELECT 1 FROM {_schema}.owner_names WHERE ticker_key=$1 AND is_npc AND NOT deleted",Key(ticker)))
                if (await npcTicker.ExecuteScalarAsync(token) is not null) throw new CorporationError("CORPORATION_TICKER_TAKEN");
            await using var allocate = Command(connection,tx,$"SELECT nextval('{_schema}.corporation_ids')");
            var id = (long)(await allocate.ExecuteScalarAsync(token))!;
            try
            {
                await using var owner = Command(connection,tx,$"INSERT INTO {_schema}.owner_names(owner_id,name_key,ticker_key) VALUES($1,$2,$3)",id,Key(name),Key(ticker));
                await owner.ExecuteNonQueryAsync(token);
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new CorporationError(error.ConstraintName?.Contains("ticker",StringComparison.Ordinal) == true ? "CORPORATION_TICKER_TAKEN" : "CORPORATION_NAME_TAKEN");
            }
            var now = _now();
            await using (var insert = Command(connection,tx,$"""
                INSERT INTO {_schema}.corporations(id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,lp_tax_rate,description,url,member_limit,friendly_fire,created_ms,settings,founding_key)
                VALUES($1,$2,$3,$4,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14::jsonb,$15)
                """,id,name,ticker,founder,character.StationId,character.SolarSystemId,request.TaxRate,request.LoyaltyPointTaxRate,request.Description,request.Url,memberLimit,request.FriendlyFire,now,settingsText,operationKey))
                await insert.ExecuteNonQueryAsync(token);
            await CanLeaveAsync(connection,tx,character,token);
            await using (var titles = Command(connection,tx,$"INSERT INTO {_schema}.titles(corporation_id,id,name) SELECT $1,1 << n,'' FROM generate_series(0,15) n",id))
                await titles.ExecuteNonQueryAsync(token);
            balance = await _wallets.AdjustAsync(connection,tx,founder,-CorporationFoundingCost,founder,39,"Corporation registration fee",now,operationKey + ":fee",token,
                referenceId: founder);
            await _walletStore.OpenAsync(connection,tx,id,0,0,token);
            await using (var shares = Command(connection,tx,$"""
                INSERT INTO {_schema}.vote_shareholders(corporation_id,shareholder_id,shares)
                VALUES($1,$1,1000)
                ON CONFLICT (corporation_id,shareholder_id) DO NOTHING
                """,id))
                await shares.ExecuteNonQueryAsync(token);
            await _wallets.OpenCorporationDivisionsAsync(connection,tx,id,token);
            await MoveAsync(connection,tx,character,id,null,now,true,token);
            return (await GetAsync(connection,tx,id,false,token))!;
        },token);
        if (balance is { } committedBalance)
            _wallets.AnnounceCommitted(new(founder, 1000, committedBalance));
        return corporation;
    }

    private async Task MoveAsync(NpgsqlConnection connection,NpgsqlTransaction tx,Character character,long corporation,long? alliance,long now,bool founder,CancellationToken token)
    {
        await using (var seed = Command(connection,tx,$"""
            INSERT INTO {_schema}.employment(character_id,corporation_id,started_ms)
            SELECT $1,$2,$3 WHERE NOT EXISTS(SELECT 1 FROM {_schema}.employment WHERE character_id=$1)
            """,character.Id,character.CorporationId,character.CreatedAt.ToUnixTimeMilliseconds()))
            await seed.ExecuteNonQueryAsync(token);
        await using (var close = Command(connection,tx,$"UPDATE {_schema}.employment SET ended_ms=$2 WHERE character_id=$1 AND ended_ms IS NULL",character.Id,now))
            await close.ExecuteNonQueryAsync(token);
        await using (var employment = Command(connection,tx,$"INSERT INTO {_schema}.employment(character_id,corporation_id,started_ms) VALUES($1,$2,$3)",character.Id,corporation,now))
            await employment.ExecuteNonQueryAsync(token);
        await using (var member = Command(connection,tx,$"""
            INSERT INTO {_schema}.members(character_id,corporation_id,started_ms,roles)
            VALUES($1,$2,$3,$4)
            ON CONFLICT(character_id) DO UPDATE SET corporation_id=$2,started_ms=$3,roles=$4,grantable_roles=0,
                roles_hq=0,grantable_hq=0,roles_base=0,grantable_base=0,roles_other=0,grantable_other=0,
                title='',base_id=NULL,title_mask=0,block_roles=false,account_key=1000,division_id=0,squadron_id=0,role_stasis_ms=NULL
            """,character.Id,corporation,now,founder ? CorporationRoles.Director : 0L))
            await member.ExecuteNonQueryAsync(token);
        await ClearPendingMemberKickAsync(connection, tx, character.Id, token);
        var destination = await GetAsync(connection,tx,corporation,false,token);
        await _characters.SetAffiliationAsync(connection,tx,character.Id,corporation,alliance,destination is null ? null : Faction(destination),token);
        if (CorporationMemberAffiliationWriter is { } writeMemberAffiliation)
            await writeMemberAffiliation(connection,tx,character.Id,corporation,token);
        if (CorporationMoveWriter is { } writeMove)
            await writeMove(connection, tx, character, corporation, now, token);
    }

    /// Returns the corporation as it was before the update.
    public const string TaxChangedTopic = "corporation.tax.changed";
    public sealed record TaxChange(long CorporationId, long ActorId, decimal Previous, decimal Current, bool LoyaltyPoints);

    public Task<Corporation> UpdateCorporationAsync(long actor,long corporation,string description,string url,decimal taxRate,decimal loyaltyPointTaxRate,bool applicationsEnabled,CancellationToken token = default)
    {
        ValidateTaxRates(taxRate,loyaltyPointTaxRate);
        return WriteAsync(async (connection,tx) =>
        {
            var before = await RequireRoleAsync(connection,tx,corporation,actor,CorporationRoles.Director,token);
            await using var update = Command(connection,tx,$"""
                UPDATE {_schema}.corporations
                SET description=$2,url=$3,tax_rate=$4,lp_tax_rate=$5,
                    settings=settings || jsonb_build_object('applicationsEnabled',$6)
                WHERE id=$1
                RETURNING tax_rate,lp_tax_rate
                """,corporation,description,url,taxRate,loyaltyPointTaxRate,applicationsEnabled);
            decimal storedTaxRate, storedLoyaltyPointTaxRate;
            await using (var reader = await update.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token))
                    throw new CorporationError("CORPORATION_NOT_FOUND");
                storedTaxRate = reader.GetDecimal(0);
                storedLoyaltyPointTaxRate = reader.GetDecimal(1);
            }
            if (_events is not null && storedTaxRate != before.TaxRate)
                await _events.PublishAsync(connection, tx, TaxChangedTopic,
                    new TaxChange(corporation, actor, before.TaxRate, storedTaxRate, false), $"corp:{corporation}", token);
            if (_events is not null && storedLoyaltyPointTaxRate != before.LoyaltyPointTaxRate)
                await _events.PublishAsync(connection, tx, TaxChangedTopic,
                    new TaxChange(corporation, actor, before.LoyaltyPointTaxRate, storedLoyaltyPointTaxRate, true), $"corp:{corporation}", token);
            return before;
        },token);
    }

    public Task<(int PreviousLimit,int NewLimit)> UpdateMemberLimitAsync(long actor,long corporation,CancellationToken token = default) =>
        WriteAsync(async (connection,tx) =>
        {
            var corp = await GetAsync(connection,tx,corporation,true,token)
                ?? throw new CorporationError("CORPORATION_NOT_FOUND");
            var member = await MemberAsync(connection,tx,actor,token);
            if (corp.IsNpc || corp.Deleted || corp.CeoId != actor || member?.CorporationId != corp.Id)
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            var skills = await _skills.ForCharacterAsync(connection,tx,actor,token);
            var memberLimit = await _memberLimitRules.MemberLimitAsync(skills,token);
            if (corp.MemberLimit != memberLimit)
            {
                await using var update = Command(connection,tx,
                    $"UPDATE {_schema}.corporations SET member_limit=$2 WHERE id=$1",corp.Id,memberLimit);
                await update.ExecuteNonQueryAsync(token);
            }
            return (corp.MemberLimit,memberLimit);
        },token);

    /// Returns the corporation as it was before the update.
    public Task<Corporation> UpdateSettingsAsync(long actor,long corporation,string jsonPatch,CancellationToken token = default) =>
        WriteAsync(async (connection,tx) =>
        {
            var before = await RequireRoleAsync(connection,tx,corporation,actor,CorporationRoles.Director,token);
            await using var update = Command(connection,tx,$"UPDATE {_schema}.corporations SET settings=settings || $2::jsonb WHERE id=$1",corporation,jsonPatch);
            await update.ExecuteNonQueryAsync(token);
            return before;
        },token);

    public Task UpdateAggressionSettingsAsync(long actor, long corporation,
        Func<NpgsqlConnection, NpgsqlTransaction, Corporation, Task<(string Patch, bool FriendlyFire)?>> updateSettings,
        CancellationToken token = default) =>
        WriteAsync(async (connection, tx) =>
        {
            await RequireRoleAsync(connection, tx, corporation, actor, CorporationRoles.Director, token);
            var before = await GetForUpdateAsync(connection, tx, corporation, token)
                ?? throw new CorporationError("CORPORATION_NOT_FOUND");
            if (await updateSettings(connection, tx, before) is not { } settings) return false;
            await using var update = Command(connection, tx,
                $"UPDATE {_schema}.corporations SET settings=settings || $2::jsonb,friendly_fire=$3 WHERE id=$1",
                corporation, settings.Patch, settings.FriendlyFire);
            await update.ExecuteNonQueryAsync(token);
            return true;
        }, token);

    public Task<Corporation> UpdateDivisionNamesAsync(long actor,long corporation,string jsonPatch,CancellationToken token = default) =>
        WriteAsync(async (connection,tx) =>
        {
            var before = await RequireRoleAsync(connection,tx,corporation,actor,CorporationRoles.Director,token);
            await using var update = Command(connection,tx,$$"""
                UPDATE {{_schema}}.corporations
                SET settings=jsonb_set(settings,'{divisionNames}',COALESCE(settings->'divisionNames','{}'::jsonb) || $2::jsonb,true)
                WHERE id=$1
                """,corporation,jsonPatch);
            await update.ExecuteNonQueryAsync(token);
            return before;
        },token);

    public async Task<CorporationWelcomeMail> GetCorpWelcomeMailAsync(long corporation,CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection,null,
            $"SELECT welcome_mail,welcome_mail_character_id,welcome_mail_change_filetime FROM {_schema}.corporations WHERE id=$1 AND NOT deleted",corporation);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new CorporationError("CORPORATION_NOT_FOUND");
        return new(reader.GetString(0),reader.IsDBNull(1) ? null : reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2));
    }

    public Task<CorporationWelcomeMail> SetCorpWelcomeMailAsync(long actor,long corporation,string welcomeMail,long changeFiletime,CancellationToken token = default) =>
        WriteAsync(async (connection,tx) =>
        {
            var corp = await GetAsync(connection,tx,corporation,true,token)
                ?? throw new CorporationError("CORPORATION_NOT_FOUND");
            var character = await _characters.LockAndGetAsync(connection,tx,actor,token);
            var member = await MemberAsync(connection,tx,actor,token);
            if (character is null || member is null || character.CorporationId != corp.Id ||
                member.CorporationId != corp.Id || corp.IsNpc || corp.Deleted)
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            var roles = CorporationRoles.Session(corp,member,character.StationId,
                await TitlesAsync(connection,tx,corp.Id,token)).AtAll;
            if ((roles & CorporationRoles.PersonnelManager) == 0)
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            await using (var current = Command(connection,tx,
                $"SELECT welcome_mail,welcome_mail_character_id,welcome_mail_change_filetime FROM {_schema}.corporations WHERE id=$1",
                corp.Id))
            await using (var reader = await current.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token)) throw new CorporationError("CORPORATION_NOT_FOUND");
                if (reader.GetString(0) == welcomeMail)
                    return new CorporationWelcomeMail(reader.GetString(0),reader.IsDBNull(1) ? null : reader.GetInt64(1),
                        reader.IsDBNull(2) ? null : reader.GetInt64(2));
            }
            await using (var update = Command(connection,tx,
                $"UPDATE {_schema}.corporations SET welcome_mail=$2,welcome_mail_character_id=$3,welcome_mail_change_filetime=$4 WHERE id=$1",
                corp.Id,welcomeMail,actor,changeFiletime))
                if (await update.ExecuteNonQueryAsync(token) != 1) throw new CorporationError("CORPORATION_NOT_FOUND");
            return new CorporationWelcomeMail(welcomeMail,actor,changeFiletime,Changed:true);
        },token);

    private const string RecruitmentAdColumns =
        "ad_id,corporation_id,channel_id,type_mask,lang_mask,description,title,create_filetime,expiry_filetime,hour_mask1,min_sp,other_mask,recruiters";

    private static CorporationRecruitmentAd ReadRecruitmentAd(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),reader.GetInt64(1),reader.GetInt64(2),reader.GetInt64(3),reader.GetInt64(4),
        reader.GetString(5),reader.GetString(6),reader.GetInt64(7),reader.GetInt64(8),reader.GetInt64(9),
        reader.GetInt64(10),reader.GetInt64(11),reader.GetFieldValue<long[]>(12));

    public async Task<IReadOnlyList<CorporationRecruitmentAd>> RecruitmentAdsAsync(
        long? corporationId = null,CancellationToken token = default)
    {
        if (corporationId is <= 0) throw new CorporationError("CORPORATION_NOT_FOUND");
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = corporationId is { } corpId
            ? Command(connection,null,$"SELECT {RecruitmentAdColumns} FROM {_schema}.corporation_recruitment_ads WHERE corporation_id=$1 ORDER BY ad_id LIMIT {MaxRecruitmentAdRows + 1}",corpId)
            : Command(connection,null,$"SELECT {RecruitmentAdColumns} FROM {_schema}.corporation_recruitment_ads ORDER BY corporation_id,ad_id LIMIT {MaxRecruitmentAdRows + 1}");
        await using var reader = await command.ExecuteReaderAsync(token);
        var ads = new List<CorporationRecruitmentAd>();
        while (await reader.ReadAsync(token))
        {
            if (ads.Count == MaxRecruitmentAdRows)
                throw new CorporationError("CORPORATION_RECRUITMENT_AD_LIMIT_EXCEEDED");
            ads.Add(ReadRecruitmentAd(reader));
        }
        return ads;
    }

    public async Task<CorporationRecruitmentAd?> RecruitmentAdAsync(long corporationId,long adId,CancellationToken token = default)
    {
        if (corporationId <= 0 || adId <= 0) return null;
        await using var connection = await _source.OpenConnectionAsync(token);
        return await RecruitmentAdAsync(connection,null,corporationId,adId,false,token);
    }

    public async Task<long[]> PublicRecruitersAsync(long adId, CancellationToken token)
    {
        if (adId <= 0) return [];
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection,null,
            $"SELECT recruiters FROM {_schema}.corporation_recruitment_ads WHERE ad_id=$1",adId);
        return await command.ExecuteScalarAsync(token) as long[] ?? [];
    }

    public async Task<int> MemberCountAsync(long corporationId, CancellationToken token) =>
        (await MemberCountsAsync([corporationId],token)).GetValueOrDefault(corporationId);

    public async Task<IReadOnlyDictionary<long,int>> MemberCountsAsync(
        IEnumerable<long> corporationIds,CancellationToken token = default)
    {
        var ids = corporationIds.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<long,int>();
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection,null,
            $"SELECT corporation_id,count(*) FROM {_schema}.members WHERE corporation_id=ANY($1) GROUP BY corporation_id",ids);
        await using var reader = await command.ExecuteReaderAsync(token);
        var counts = new Dictionary<long,int>();
        while (await reader.ReadAsync(token)) counts[reader.GetInt64(0)] = checked((int)reader.GetInt64(1));
        return counts;
    }

    public Task<long> CreateRecruitmentAdAsync(long corporationId,long actorId,long channelId,long typeMask,long langMask,
        string description,string title,long createFiletime,long expiryFiletime,long hourMask1,long minSP,long otherMask,
        IReadOnlyList<long> recruiters,string? requestKey,string? requestFingerprint,CancellationToken token = default)
    {
        if (corporationId <= 0 || actorId <= 0 || channelId < 0 || typeMask < 0 || langMask < 0 ||
            createFiletime <= 0 || expiryFiletime <= createFiletime || hourMask1 < 0 || minSP < 0 || otherMask < 0 ||
            recruiters.Any(id => id <= 0) || recruiters.Distinct().Count() != recruiters.Count ||
            (requestKey is null) != (requestFingerprint is null))
            throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_AD");

        return WriteAsync(async (connection,tx) =>
        {
            await RequireRecruitmentManagerAsync(connection,tx,corporationId,actorId,token);
            await ValidateRecruitersAsync(connection,tx,corporationId,recruiters,token);
            await using var command = Command(connection,tx,$"""
                INSERT INTO {_schema}.corporation_recruitment_ads
                    (corporation_id,channel_id,type_mask,lang_mask,description,title,create_filetime,expiry_filetime,
                     hour_mask1,min_sp,other_mask,recruiters,create_request_key,create_request_fingerprint)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14)
                ON CONFLICT(create_request_key) DO UPDATE SET create_request_key=EXCLUDED.create_request_key
                RETURNING ad_id,create_request_fingerprint
                """,corporationId,channelId,typeMask,langMask,description,title,createFiletime,expiryFiletime,
                hourMask1,minSP,otherMask,recruiters.ToArray(),requestKey,requestFingerprint);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new CorporationError("CORPORATION_RECRUITMENT_AD_CREATE_FAILED");
            var id = reader.GetInt64(0);
            var storedFingerprint = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (storedFingerprint != requestFingerprint)
                throw new CorporationError("CORPORATION_OPERATION_CONFLICT");
            return id;
        },token);
    }

    public Task<bool> UpdateRecruitmentAdAsync(long corporationId,long actorId,long adId,long typeMask,long langMask,
        string description,string title,long hourMask1,long minSP,long otherMask,long addedDays,long nowFiletime,
        IReadOnlyList<long> recruiters,CancellationToken token = default)
    {
        if (corporationId <= 0 || actorId <= 0 || adId <= 0 || typeMask < 0 || langMask < 0 || hourMask1 < 0 ||
            minSP < 0 || otherMask < 0 || addedDays < 0 || nowFiletime <= 0 ||
            recruiters.Any(id => id <= 0) || recruiters.Distinct().Count() != recruiters.Count)
            throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_AD");

        return WriteAsync(async (connection,tx) =>
        {
            await RequireRecruitmentManagerAsync(connection,tx,corporationId,actorId,token);
            await ValidateRecruitersAsync(connection,tx,corporationId,recruiters,token);
            var current = await RecruitmentAdAsync(connection,tx,corporationId,adId,true,token);
            if (current is null) return false;
            var expiryFiletime = current.ExpiryFiletime;
            if (addedDays > 0)
                expiryFiletime = checked(Math.Max(expiryFiletime,nowFiletime) + addedDays*864_000_000_000L);
            await using var command = Command(connection,tx,$"""
                UPDATE {_schema}.corporation_recruitment_ads
                SET type_mask=$3,lang_mask=$4,description=$5,title=$6,expiry_filetime=$7,
                    hour_mask1=$8,min_sp=$9,other_mask=$10,recruiters=$11
                WHERE corporation_id=$1 AND ad_id=$2
                """,corporationId,adId,typeMask,langMask,description,title,expiryFiletime,hourMask1,minSP,otherMask,
                recruiters.ToArray());
            return await command.ExecuteNonQueryAsync(token) == 1;
        },token);
    }

    public Task<bool> DeleteRecruitmentAdAsync(long corporationId,long actorId,long adId,CancellationToken token = default)
    {
        if (corporationId <= 0 || actorId <= 0 || adId <= 0)
            throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_AD");
        return WriteAsync(async (connection,tx) =>
        {
            await RequireRecruitmentManagerAsync(connection,tx,corporationId,actorId,token);
            await using var command = Command(connection,tx,
                $"DELETE FROM {_schema}.corporation_recruitment_ads WHERE corporation_id=$1 AND ad_id=$2",
                corporationId,adId);
            return await command.ExecuteNonQueryAsync(token) == 1;
        },token);
    }

    private async Task<CorporationRecruitmentAd?> RecruitmentAdAsync(NpgsqlConnection connection,NpgsqlTransaction? tx,
        long corporationId,long adId,bool locked,CancellationToken token)
    {
        await using var command = Command(connection,tx,
            $"SELECT {RecruitmentAdColumns} FROM {_schema}.corporation_recruitment_ads WHERE corporation_id=$1 AND ad_id=$2" +
                (locked ? " FOR UPDATE" : ""),corporationId,adId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadRecruitmentAd(reader) : null;
    }

    private async Task RequireRecruitmentManagerAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        long corporationId,long actorId,CancellationToken token)
    {
        var corporation = await GetAsync(connection,transaction,corporationId,true,token)
            ?? throw new CorporationError("CORPORATION_NOT_FOUND");
        var character = await _characters.LockAndGetAsync(connection,transaction,actorId,token)
            ?? throw new CorporationError("CHARACTER_NOT_FOUND");
        var member = await MemberAsync(connection,transaction,actorId,token);
        if (corporation.IsNpc || corporation.Deleted || character.CorporationId != corporationId || member is null)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (corporation.CeoId == actorId && !corporation.CeoRolesSuspended) return;
        var roles = CorporationRoles.Session(corporation,member,character.StationId,
            await TitlesAsync(connection,transaction,corporationId,token)).AtAll;
        if ((roles & (CorporationRoles.Director|CorporationRoles.PersonnelManager)) == 0)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
    }

    private async Task ValidateRecruitersAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        long corporationId,IReadOnlyList<long> recruiterIds,CancellationToken token)
    {
        foreach (var recruiterId in recruiterIds)
            if (await MemberAsync(connection,transaction,recruiterId,token) is not { } member ||
                member.CorporationId != corporationId)
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
    }

}
