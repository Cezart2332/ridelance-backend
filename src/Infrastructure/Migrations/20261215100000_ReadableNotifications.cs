using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Notificările deja trimise clienților, cu textul nou:
/// - plata abonamentului arăta cheia internă din Stripe („abonament Plan plan:pfa-full|cycle:Monthly|bcr:1
///   (0.00 lei)”) sau numele din cod („Plan PfaFull”); acum „PFA Full, lunar”, suma în format românesc, iar
///   la 0 lei „Abonament activ”;
/// - pasul „ARR &amp; Cont Flotă” și actele lui n-aveau secțiune, așa că „Deschide” ducea la onboarding,
///   respectiv la toate documentele, nu la pasul sau la actul anunțat.
/// </summary>
public partial class ReadableNotifications : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE notifications AS n
            SET text = CASE
                    WHEN x.amount ~ '^0([.,]0+)?$' THEN 'Abonament activ: ' || x.label || '.'
                    ELSE 'Plată confirmată: abonament ' || x.label || ' (' ||
                         CASE WHEN x.amount ~ ',[0-9]{2}$' THEN x.amount ELSE replace(replace(x.amount, ',', ''), '.', ',') END ||
                         ' lei).'
                END
            FROM (
                SELECT id,
                       CASE
                           WHEN text ILIKE '%pfalone%' OR text ILIKE '%plan:solo%' THEN 'PFAlone'
                           WHEN text ILIKE '%fleet%' THEN 'Fleet'
                           ELSE 'PFA Full'
                       END ||
                       CASE
                           WHEN text ILIKE '%cycle:annual%' THEN ', anual'
                           WHEN text ILIKE '%cycle:%' THEN ', lunar'
                           ELSE ''
                       END AS label,
                       substring(text from '\(([0-9.,]+) lei\)\.?$') AS amount
                FROM notifications
                WHERE type = 'PaymentConfirmed' AND text LIKE 'Plată confirmată: abonament Plan %'
            ) AS x
            WHERE n.id = x.id AND x.amount IS NOT NULL;
            """);

        migrationBuilder.Sql("""
            UPDATE notifications
            SET text = regexp_replace(text, '^ARR & Cont Flotă: ', '„ARR & Cont Flotă”: '),
                section_key = 'ArrFleet'
            WHERE type = 'OnboardingStepUpdate' AND text LIKE 'ARR & Cont Flotă: %';

            UPDATE notifications
            SET section_key = 'ArrFleet'
            WHERE type = 'OnboardingStepUpdate' AND section_key IS NULL AND text LIKE 'Pasul „ARR & Cont Flotă” a fost redeschis%';

            UPDATE notifications
            SET section_key = CASE substring(text from '^Ai un document nou în dashboard: (.*)\.$')
                    WHEN 'Autorizație de transport' THEN 'AutorizatieTransportAlternativ'
                    WHEN 'Copie conformă' THEN 'CopieConforma'
                    WHEN 'Ecuson Uber' THEN 'EcusonUber'
                    WHEN 'Ecuson Bolt' THEN 'EcusonBolt'
                    ELSE section_key
                END,
                text = regexp_replace(text, '^Ai un document nou în dashboard: ', 'Ai un document nou: ')
            WHERE type = 'DocumentStatusUpdate' AND text LIKE 'Ai un document nou în dashboard: %';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Doar texte: varianta veche nu merită refăcută.
    }
}
