using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

[Authorize]
[Route("CompanyAccounts")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CompanyAccountsController : Controller
{
    private readonly CompanyAccountsService _service;
    private readonly IPmsMasterService _master;
    private readonly ILogger<CompanyAccountsController> _logger;

    public CompanyAccountsController(IConfiguration configuration, IPmsMasterService master,
        ILogger<CompanyAccountsController> logger)
    {
        _service = new CompanyAccountsService(configuration);
        _master = master;
        _logger = logger;
    }

    [HttpGet("")]
    [HttpGet("Index")]
    [HttpGet("/CompanyAccounts.aspx")]
    public async Task<IActionResult> Index(long? id, string? picker, string? expectedHotelId, CancellationToken ct)
    {
        var scope = await _master.GetOrBuildAsync(HttpContext, ct);
        if (!CanManage(scope)) return Forbid();
        if (picker == "1" && !SameHotel(scope,expectedHotelId)) return HotelChanged();
        try
        {
            var rows = await _service.ListAsync(scope.HotelId,ct);
            var selected = id.HasValue ? rows.FirstOrDefault(c => c.Id == id.Value) : null;
            if (id.HasValue && selected == null) return NotFound();
            return View(new CompanyAccountsViewModel
            {
                HotelName=scope.HotelName,HotelId=scope.HotelId,Companies=rows,Selected=selected,
                Input=selected?.ToInput()??new CompanyAccountInput()
            });
        }
        catch(SqlException ex)
        {
            _logger.LogWarning("Company accounts list failed. SQL error {ErrorNumber}.",ex.Number);
            return View(new CompanyAccountsViewModel { HotelName=scope.HotelName,HotelId=scope.HotelId,CanSave=false,
                Error="Company accounts could not be loaded. Please check the existing company setup." });
        }
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? expectedHotelId,CancellationToken ct)
    {
        var scope=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanManage(scope)) return Forbid();
        if(!SameHotel(scope,expectedHotelId)) return HotelChanged();
        try
        {
            var rows=await _service.ListAsync(scope.HotelId,ct);
            return Json(new {success=true,companies=rows.Select(CompanyAccountClientRow.From).ToList()});
        }
        catch(SqlException ex)
        {
            _logger.LogWarning("Company accounts list failed. SQL error {ErrorNumber}.",ex.Number);
            return StatusCode(500,new {success=false,message="Could not load companies. Please try again."});
        }
    }

    // Minimal lookup for the original reservation form. No login or contact details are exposed.
    [HttpGet("Lookup")]
    public async Task<IActionResult> Lookup(string? expectedHotelId,CancellationToken ct)
    {
        var scope=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanManage(scope)) return Forbid();
        if(!SameHotel(scope,expectedHotelId)) return HotelChanged();
        try
        {
            var rows=await _service.ListAsync(scope.HotelId,ct);
            return Json(new {success=true,companies=rows.Where(c=>c.IsActive).Select(c=>new {
                id=c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),company=c.Company
            }).ToList()});
        }
        catch(SqlException ex)
        {
            _logger.LogWarning("Company lookup failed. SQL error {ErrorNumber}.",ex.Number);
            return StatusCode(500,new {success=false,message="Could not refresh companies."});
        }
    }

    [HttpGet("Details")]
    public async Task<IActionResult> Details(long id,string? expectedHotelId,CancellationToken ct)
    {
        var scope=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanManage(scope)) return Forbid();
        if(!SameHotel(scope,expectedHotelId)) return HotelChanged();
        if(id<=0||!ModelState.IsValid)
            return BadRequest(new {success=false,message="Invalid company."});
        try
        {
            var row=await _service.GetAsync(scope.HotelId,id,ct);
            if(row==null) return NotFound(new {success=false,message="Company not found in this hotel."});
            return Json(new {success=true,company=CompanyAccountClientRow.From(row)});
        }
        catch(SqlException ex)
        {
            _logger.LogWarning("Company detail load failed. SQL error {ErrorNumber}.",ex.Number);
            return StatusCode(500,new {success=false,message="Could not open the company. Please try again."});
        }
    }

    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save([Bind(Prefix="Input")] CompanyAccountInput input,
        [FromForm]string? expectedHotelId,CancellationToken ct)
    {
        var scope=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanManage(scope)) return Forbid();
        if(!SameHotel(scope,expectedHotelId)) return HotelChanged();
        if(!ModelState.IsValid)
            return BadRequest(new {success=false,message="Check the entered company and user details."});
        try
        {
            var saved=await _service.SaveAsync(scope.HotelId,scope.UserName,
                HttpContext.Connection.RemoteIpAddress?.ToString()??"",input,ct);
            return Json(new {success=true,message=input.Id.HasValue?"Company updated.":"Company created.",
                company=CompanyAccountClientRow.From(saved)});
        }
        catch(CompanyAccountValidationException ex)
        {
            return BadRequest(new {success=false,message=ex.Message});
        }
        catch(SqlException ex)
        {
            // Do not log SQL parameter values or truncation details (may contain credentials).
            _logger.LogWarning("Company account save failed. SQL error {ErrorNumber}.",ex.Number);
            return StatusCode(500,new {success=false,message="Unable to confirm the save. Refresh the company list before retrying."});
        }
    }

    [HttpPost("SetActive")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetActive([FromForm]long id,[FromForm]bool? isActive,
        [FromForm]string? expectedHotelId,CancellationToken ct)
    {
        var scope=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanManage(scope)) return Forbid();
        if(!SameHotel(scope,expectedHotelId)) return HotelChanged();
        if(id<=0||!isActive.HasValue||!ModelState.IsValid)
            return BadRequest(new {success=false,message="Invalid company status."});
        try
        {
            var saved=await _service.SetActiveAsync(scope.HotelId,id,isActive.Value,scope.UserName,
                HttpContext.Connection.RemoteIpAddress?.ToString()??"",ct);
            return Json(new {success=true,message=isActive.Value?"Company activated.":"Company deactivated.",
                company=CompanyAccountClientRow.From(saved)});
        }
        catch(CompanyAccountValidationException ex)
        {
            return BadRequest(new {success=false,message=ex.Message});
        }
        catch(SqlException ex)
        {
            _logger.LogWarning("Company status update failed. SQL error {ErrorNumber}.",ex.Number);
            return StatusCode(500,new {success=false,message="Could not confirm the company status. Refresh the list before retrying."});
        }
    }

    // ExpectedHotelId is solely a stale-tab check; authentication, permission and the hotel
    // used by SQL always come from the PMS master scope.
    private static bool SameHotel(PmsMasterViewModel scope,string? expectedHotelId) =>
        string.Equals(scope.HotelId,expectedHotelId,StringComparison.Ordinal);
    private IActionResult HotelChanged()=>StatusCode(409,new {success=false,
        message="The selected hotel has changed. Reopen Company Accounts to continue."});

    private static bool CanManage(PmsMasterViewModel scope)
    {
        if(!scope.IsValidSession||!scope.IsActiveAccount||scope.SubscriptionExpired||
           string.IsNullOrWhiteSpace(scope.UserId)||string.IsNullOrWhiteSpace(scope.HotelId)||
           scope.HotelId=="-1"||scope.Role.Equals("Council",StringComparison.OrdinalIgnoreCase))
            return false;
        if(scope.Role.Equals("hotel",StringComparison.OrdinalIgnoreCase)||
           scope.Role.Equals("SuperUser",StringComparison.OrdinalIgnoreCase)) return true;
        static bool IsCompanyPage(PmsNavigationItem item) =>
            item.PageName.Trim().Equals("CompanyAccounts",StringComparison.OrdinalIgnoreCase)||
            item.PageName.Trim().Equals("CompanyAccounts.aspx",StringComparison.OrdinalIgnoreCase);
        return scope.LeftNavigation.SelectMany(c=>c.Items).Any(IsCompanyPage)||
            scope.TopNavigation.Any(IsCompanyPage);
    }
}
