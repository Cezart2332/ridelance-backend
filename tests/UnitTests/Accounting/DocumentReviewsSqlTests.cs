using Application.Accounting.Ledger;
using Domain.Documents;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Microsoft.EntityFrameworkCore;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Filtrul „documentul justifică deja o plată” se traduce în SQL, nu doar în memorie.</summary>
public sealed class DocumentReviewsSqlTests
{
    private sealed class NoEvents : IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public void SettledDocuments_TranslateToSql()
    {
        using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql("Host=localhost;Database=none").UseSnakeCaseNamingConvention().Options, new NoEvents());
        IQueryable<Guid> settled = DocumentReviews.SettledDocumentIds(db);

        db.Documents.Where(d => d.Status == DocumentStatus.Pending && !settled.Contains(d.Id)).ToQueryString().ShouldContain("ledger_entries");
        db.Documents.Select(d => new { d.UserId, Status = d.Status == DocumentStatus.Pending && settled.Contains(d.Id) ? DocumentStatus.Verified : d.Status })
            .ToQueryString().ShouldContain("ledger_entries");
        db.LedgerEntries.Where(e => e.SourceDocumentId != null && db.Documents.Any(d => d.Id == e.SourceDocumentId && d.UserId == Guid.Empty))
            .ToQueryString().ShouldContain("source_document_id");
    }
}
