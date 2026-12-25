using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevBoard.Core;

public sealed record FieldError(string Field, string Message);

public sealed class Result<T>
{
    public T? Data { get; init; }
    public List<FieldError> Errors { get; init; } = new();
    public bool NotFound { get; init; }
    public bool Ambiguous { get; init; }
    public int Status => Errors.Count > 0 ? (NotFound ? 404 : Ambiguous ? 400 : 400) : 200;
    public bool Ok => Errors.Count == 0;

    public static Result<T> OkResult(T data) => new() { Data = data };
    public static Result<T> Fail(string field, string message, bool notFound = false, bool ambiguous = false) =>
        new() { Errors = new List<FieldError> { new(field, message) }, NotFound = notFound, Ambiguous = ambiguous };
    public static Result<T> Fail(List<FieldError> errors, bool notFound = false, bool ambiguous = false) =>
        new() { Errors = errors, NotFound = notFound, Ambiguous = ambiguous };

    public object ToResponse()
    {
        if (!Ok) return new Dictionary<string, object>
        {
            ["success"] = false,
            ["errors"] = Errors.Select(e => new Dictionary<string, object> { ["field"] = e.Field, ["message"] = e.Message }).ToArray(),
        };
        return new Dictionary<string, object> { ["success"] = true, ["data"] = Data! };
    }
}

public sealed class PagedResult<T>
{
    public List<T> List { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
    public bool HasMore { get; set; }
    public bool Paginated { get; set; }
    public Dictionary<string, object>? Extra { get; set; }

    public object ToResponse(Dictionary<string, object>? extra = null)
    {
        var d = new Dictionary<string, object>
        {
            ["success"] = true,
            ["data"] = List,
            ["total"] = Total,
            ["page"] = Page,
            ["page_size"] = PageSize,
            ["total_pages"] = TotalPages,
            ["has_more"] = HasMore,
            ["paginated"] = Paginated,
        };
        if (Extra != null) foreach (var kv in Extra) d[kv.Key] = kv.Value;
        if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
        return d;
    }

    public static PagedResult<T> Make(IEnumerable<T> items, int total, int? page, int? limit)
    {
        if (!page.HasValue && !limit.HasValue)
        {
            var all = items.ToList();
            return new PagedResult<T>
            {
                List = all, Total = total, Page = 1,
                PageSize = total, TotalPages = total > 0 ? 1 : 0,
                HasMore = false, Paginated = false,
            };
        }
        var p = Math.Max(1, page ?? 1);
        var l = Math.Max(1, limit ?? 10);
        var list = items.ToList();
        var totalPages = (int)Math.Ceiling(total / (double)l);
        return new PagedResult<T>
        {
            List = list, Total = total, Page = p, PageSize = l,
            TotalPages = totalPages, HasMore = p < totalPages, Paginated = true,
        };
    }
}
