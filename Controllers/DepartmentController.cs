using System.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SourcingTenderManagement.Services;
using SourcingTenderManagement.Data;
using SourcingTenderManagement.Models;
using SourcingTenderManagement.Models.Entities;

namespace SourcingTenderManagement.Controllers;

[Authorize(Roles = RoleNames.Department)]
[AutoValidateAntiforgeryToken]
public class DepartmentController(ApplicationDbContext db, UserManager<ApplicationUser> users)
    : Controller
{
    public IActionResult Index() => RedirectToAction(nameof(Dashboard));

    // Pass all department requests to the dashboard for totals, progress, and the five latest requests.
    public async Task<IActionResult> Dashboard()
    {
        var user = await users.GetUserAsync(User);
        if (user?.DepartmentId == null) return Forbid();
        return View(await DepartmentRequests(user).OrderByDescending(r => r.CreatedAt).ToListAsync());
    }

    // Show the department's request history, with optional search and progress filters, newest first.
    public async Task<IActionResult> Requests(string? q, string? status)
    {
        var user = await users.GetUserAsync(User);
        if (user?.DepartmentId == null) return Forbid();
        var requests = DepartmentRequests(user).Include(r => r.RequestedByUser).AsQueryable();
        if (!string.IsNullOrWhiteSpace(q))
        {
            q = q.Trim();
            var reference = q.StartsWith('#') ? q[1..].TrimStart() : q;
            requests = int.TryParse(reference, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var requestId)
                ? requests.Where(r => r.Title.Contains(q) || r.PurchaseRequestId == requestId)
                : requests.Where(r => r.Title.Contains(q));
        }
        if (!string.IsNullOrWhiteSpace(status)) requests = DepartmentRequestProgress.Filter(requests, status);
        ViewBag.Query = q;
        ViewBag.Status = status;
        return View(await requests.OrderByDescending(r => r.CreatedAt).ToListAsync());
    }

    // Open one request from the user's department and allow its author to edit it if it was returned.
    public async Task<IActionResult> Details(int id)
    {
        var user = await users.GetUserAsync(User);
        if (user?.DepartmentId == null) return Forbid();

        var request = await DepartmentRequests(user)
            .Include(r => r.RequestedByUser).Include(r => r.ReviewedByUser)
            .Include(r => r.PurchaseRequestItems)
            .SingleOrDefaultAsync(r => r.PurchaseRequestId == id);
        if (request == null) return NotFound();

        ViewData["CanEdit"] = request.RequestedByUserId == user.Id && request.Status == "Returned";

        return View(request);
    }

    // Open the new purchase request form with one blank item row.
    [HttpGet]
    public async Task<IActionResult> Create()
    {
        var user = await users.GetUserAsync(User);
        if (user?.DepartmentId == null) return Forbid();
        return View("RequestForm", new PurchaseRequestForm { Items = [new()] });
    }

    // Validate and save a new purchase request, notify sourcing officers, and open its details page.
    [HttpPost]
    public async Task<IActionResult> Create(PurchaseRequestForm form)
    {
        var user = await users.GetUserAsync(User);
        if (user?.DepartmentId == null) return Forbid();
        if (!ModelState.IsValid) return View("RequestForm", form);

        var request = new PurchaseRequest
        {
            DepartmentId = user.DepartmentId.Value,
            RequestedByUserId = user.Id
        };
        form.ApplyTo(request);
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.PurchaseRequests.Add(request);
        await db.SaveChangesAsync();

        // Queue in-app notifications for sourcing officers about the new request.
        await AddSubmissionNotifications(request, resubmitted: false);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        TempData["ActionSuccess"] = "Purchase request submitted to the sourcing officer for review.";
        return RedirectToAction(nameof(Details), new { id = request.PurchaseRequestId });
    }

    // Open the edit form for a returned request and prefill it with the original values and items.
    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var user = await users.GetUserAsync(User);
        if (user?.DepartmentId == null) return Forbid();
        var request = await DepartmentRequests(user).Include(r => r.PurchaseRequestItems)
            .SingleOrDefaultAsync(r => r.PurchaseRequestId == id && r.RequestedByUserId == user.Id);
        if (request == null) return NotFound();
        if (request.Status != "Returned") return Conflict("Only returned requests can be resubmitted.");

        SetEditViewData(request);
        return View("RequestForm", new PurchaseRequestForm
        {
            Title = request.Title,
            Reason = request.Reason,
            Priority = request.Priority,
            TargetDate = request.TargetDate,
            Items = request.PurchaseRequestItems.OrderBy(i => i.PurchaseRequestItemId)
                .Select(i => new PurchaseRequestItemForm
                {
                    ItemName = i.ItemName,
                    Quantity = i.Quantity,
                    Unit = i.Unit,
                    Specifications = i.Specifications,
                    LegalWarrantyMonths = i.LegalWarrantyMonths
                }).ToList()
        });
    }

    // Save the author's changes to a returned request and resubmit it to Sourcing.
    [HttpPost]
    public async Task<IActionResult> Edit(int id, PurchaseRequestForm form)
    {
        var user = await users.GetUserAsync(User);
        if (user?.DepartmentId == null) return Forbid();

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var request = await db.PurchaseRequests.Include(r => r.PurchaseRequestItems)
            .SingleOrDefaultAsync(r => r.PurchaseRequestId == id && r.DepartmentId == user.DepartmentId
                && r.RequestedByUserId == user.Id);
        if (request == null) return NotFound();
        if (request.Status != "Returned") return Conflict("Only returned requests can be resubmitted.");
        if (!ModelState.IsValid)
        {
            SetEditViewData(request);
            return View("RequestForm", form);
        }

        db.PurchaseRequestItems.RemoveRange(request.PurchaseRequestItems);
        request.PurchaseRequestItems.Clear();
        form.ApplyTo(request);
        await AddSubmissionNotifications(request, resubmitted: true);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        TempData["ActionSuccess"] = "Updated request resubmitted to the sourcing officer.";
        return RedirectToAction(nameof(Details), new { id });
    }

    public IActionResult Clarifications() => RedirectToAction("Index", "Clarification");

    // Queue a notification for each eligible sourcing officer with a link to review the request.
    private async Task AddSubmissionNotifications(PurchaseRequest request, bool resubmitted)
    {
        var officers = await users.GetUsersInRoleAsync(RoleNames.SourcingOfficer);
        var recipients = officers.Where(officer => officer.IsActive &&
            (request.ReviewedByUserId == null || officer.Id == request.ReviewedByUserId));
        var reviewUrl = Url.Action(
            nameof(SourcingOfficerController.Requests), "SourcingOfficer", new { id = request.PurchaseRequestId });

        db.Notifications.AddRange(recipients.Select(officer => new Notification
        {
            UserId = officer.Id,
            Title = resubmitted ? "Purchase request resubmitted" : "New purchase request",
            Message = $"Request #{request.PurchaseRequestId}: {request.Title}",
            RelativeUrl = reviewUrl,
            CreatedAt = DateTime.UtcNow
        }));
    }

    // Build the shared query for requests in the signed-in user's department.
    private IQueryable<PurchaseRequest> DepartmentRequests(ApplicationUser user) =>
        db.PurchaseRequests.AsNoTracking().AsSplitQuery().Include(r => r.Department).Include(r => r.Tenders)
            .InDepartment(user.DepartmentId);

    // Give the shared request form the ID to edit and the officer's review notes to display.
    private void SetEditViewData(PurchaseRequest request)
    {
        ViewData["RequestId"] = request.PurchaseRequestId;
        ViewData["ReviewNotes"] = request.ReviewNotes;
    }
}