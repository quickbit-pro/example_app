using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NeoBanking.Api.Auth;
using NeoBanking.Api.Support;
using NeoBanking.Application.Security;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Persistence;

namespace NeoBanking.Api.Controllers;

[Authorize]
[Route("api/v1/mobile/support-tickets")]
public sealed class MobileSupportTicketsController(NeoBankingDbContext db) : ApiControllerBase
{
    private bool Identity(out Guid companyId, out Guid userId)
    {
        userId = default;
        return TryGetCompanyInstallationId(out companyId) &&
            TryGetLocalUserId(out var localId) && Guid.TryParse(localId, out userId);
    }

    [HttpGet]
    public async Task<ActionResult<SupportTicketPage>> List(
        [FromQuery] int offset = 0, [FromQuery] int limit = 30, CancellationToken cancellationToken = default)
    {
        if (!Identity(out var companyId, out var userId)) return Unauthorized();
        var query = db.SupportTickets.AsNoTracking()
            .Where(x => x.CompanyInstallationId == companyId && x.UserId == userId);
        var count = await query.CountAsync(cancellationToken);
        var tickets = await query.OrderByDescending(x => x.UpdatedAt).ThenByDescending(x => x.Id)
            .Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 100)).ToListAsync(cancellationToken);
        return Ok(new SupportTicketPage(tickets.Select(x => SupportTicketResponses.Summary(x)).ToList(), count));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<SupportTicketDetail>> Get(Guid id, CancellationToken cancellationToken)
    {
        if (!Identity(out var companyId, out var userId)) return Unauthorized();
        var ticket = await db.SupportTickets.AsNoTracking().Include(x => x.Messages)
            .SingleOrDefaultAsync(x => x.Id == id && x.CompanyInstallationId == companyId && x.UserId == userId, cancellationToken);
        return ticket is null ? NotFound() : Ok(await EqualsComplaintForwarding.Detail(db, ticket, false, cancellationToken));
    }

    [HttpPost]
    public async Task<ActionResult<SupportTicketDetail>> Create(
        [FromBody] CreateSupportTicketRequest request, CancellationToken cancellationToken)
    {
        if (!Identity(out var companyId, out var userId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.Subject) || request.Subject.Length > 160 || !SupportTicketResponses.ValidBody(request.Body))
            return BadRequest(new { message = "Enter a subject (up to 160 characters) and a message (up to 8,000 characters)." });
        if (!await db.Users.AnyAsync(x => x.Id == userId && x.CompanyInstallationId == companyId, cancellationToken))
            return Unauthorized();
        var ticket = new SupportTicket
        {
            CompanyInstallationId = companyId, UserId = userId, Subject = request.Subject.Trim(),
            Messages = [new SupportTicketMessage { AuthorUserId = userId, Body = request.Body.Trim() }]
        };
        db.SupportTickets.Add(ticket);
        await db.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = ticket.Id }, SupportTicketResponses.Detail(ticket));
    }

    public sealed record AccountClosureRequest(Guid RequestId);

    public const string AccountClosureSubject = "Account closure request";
    public const string AccountClosureBody =
        "I would like to close my account. Please contact me to confirm and complete the closure.";

    /// <summary>
    /// Asks support to close the caller's account. This only files a ticket: it never changes the user or
    /// account status, support performs the closure. One open request per member; repeats return it.
    /// </summary>
    [HttpPost("account-closure")]
    [Authorize(Policy = AuthorizationPolicyNames.User)]
    [EnableRateLimiting(RateLimitPolicies.PeerSensitive)]
    public async Task<ActionResult<SupportTicketDetail>> RequestAccountClosure(
        [FromBody] AccountClosureRequest request, CancellationToken cancellationToken)
    {
        if (!Identity(out var companyId, out var userId)) return Unauthorized();
        if (request is null || request.RequestId == Guid.Empty)
            return BadRequest(new { message = "A request id is required." });
        if (!await db.Users.AnyAsync(x => x.Id == userId && x.CompanyInstallationId == companyId, cancellationToken))
            return Unauthorized();

        var open = await FindOpenClosureAsync(companyId, userId, cancellationToken);
        if (open != null) return Ok(SupportTicketResponses.Detail(open));
        // A reused id that belongs to somebody else (or to another ticket) must not leak it.
        if (await db.SupportTickets.AnyAsync(x => x.Id == request.RequestId, cancellationToken))
            return Conflict(new { message = "This request id has already been used." });

        var ticket = new SupportTicket
        {
            Id = request.RequestId, CompanyInstallationId = companyId, UserId = userId,
            Subject = AccountClosureSubject, Kind = SupportTicketKinds.AccountClosure,
            Messages = [new SupportTicketMessage { AuthorUserId = userId, Body = AccountClosureBody }]
        };
        db.SupportTickets.Add(ticket);
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException)
        {
            // A double tap or race hit the primary key or the one-open-closure index.
            db.ChangeTracker.Clear();
            var raced = await FindOpenClosureAsync(companyId, userId, cancellationToken);
            if (raced == null) throw;
            return Ok(SupportTicketResponses.Detail(raced));
        }
        return CreatedAtAction(nameof(Get), new { id = ticket.Id }, SupportTicketResponses.Detail(ticket));
    }

    private Task<SupportTicket?> FindOpenClosureAsync(Guid companyId, Guid userId, CancellationToken cancellationToken) =>
        db.SupportTickets.AsNoTracking().Include(x => x.Messages).SingleOrDefaultAsync(x =>
            x.CompanyInstallationId == companyId && x.UserId == userId &&
            x.Kind == SupportTicketKinds.AccountClosure && x.Status != SupportTicketStatuses.Resolved, cancellationToken);

    [HttpPost("{id:guid}/replies")]
    public async Task<ActionResult<SupportTicketDetail>> Reply(
        Guid id, [FromBody] ReplyToSupportTicketRequest request, CancellationToken cancellationToken)
    {
        if (!Identity(out var companyId, out var userId)) return Unauthorized();
        if (!SupportTicketResponses.ValidBody(request.Body)) return BadRequest(new { message = "Enter a reply of up to 8,000 characters." });
        var ticket = await db.SupportTickets.Include(x => x.Messages)
            .SingleOrDefaultAsync(x => x.Id == id && x.CompanyInstallationId == companyId && x.UserId == userId, cancellationToken);
        if (ticket is null) return NotFound();
        if (request.Revision != ticket.Revision) return TicketChanged();
        var message = new SupportTicketMessage { TicketId = ticket.Id, AuthorUserId = userId, Body = request.Body.Trim() };
        db.SupportTicketMessages.Add(message);
        var forwarding = await db.EmailMessages.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == ticket.Id && x.CompanyInstallationId == companyId && x.TemplateKey == EqualsComplaintForwarding.Template, cancellationToken);
        if (forwarding != null) {
            var text = forwarding.TextBody + $"\n\nCustomer follow-up ({DateTimeOffset.UtcNow:O}):\n{request.Body.Trim()}";
            db.EmailMessages.Add(new EmailMessage {
                Id = message.Id, CompanyInstallationId = companyId, UserId = userId,
                TemplateKey = forwarding.TemplateKey, ToEmail = forwarding.ToEmail, ToName = forwarding.ToName,
                Subject = forwarding.Subject + " - customer follow-up", TextBody = text,
                HtmlBody = $"<pre style=\"white-space:pre-wrap\">{System.Net.WebUtility.HtmlEncode(text)}</pre>",
                Status = forwarding.Status == "staging_preview" ? "staging_preview" : "pending",
                NextAttemptAt = DateTimeOffset.UtcNow, MetadataJson = forwarding.MetadataJson
            });
        }
        // A reply on a resolved ticket reopens it for support.
        ticket.Status = SupportTicketStatuses.AwaitingSupport;
        ticket.Revision = Guid.NewGuid();
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return TicketChanged(); }
        catch (DbUpdateException) when (ticket.Kind == SupportTicketKinds.AccountClosure)
        {
            // Reopening would give this member two open closure requests.
            return Conflict(new { message = "You already have an open account closure request. Please reply on that ticket instead." });
        }
        return Ok(await EqualsComplaintForwarding.Detail(db, ticket, false, cancellationToken));
    }

    private ConflictObjectResult TicketChanged() => Conflict(new { message = "This ticket has changed. Refresh it before submitting your reply. Your draft has been kept." });
}
