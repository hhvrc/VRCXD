using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace VRCX.Common.VrcxDb;

// SQLite LIKE is case-insensitive for ASCII by default. Keep the supplied escape character
// so a literal percent or underscore in a display name does not become a wildcard.
internal sealed class LocalSearch : ExpressionVisitor, IQueryExpressionInterceptor
{
    public static readonly LocalSearch Instance = new();

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        Visit(queryExpression);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Method.DeclaringType == typeof(NpgsqlDbFunctionsExtensions) && node.Method.Name == "ILike")
            return Expression.Call(typeof(DbFunctionsExtensions), nameof(DbFunctionsExtensions.Like), null, Visit(node.Arguments).ToArray());
        // Npgsql has array_to_string for this. Here the array is a JSON text column.
        if (node.Method.DeclaringType == typeof(string) && node.Method.Name == nameof(string.Join) &&
            node.Arguments is [{ } separator, { } values] && separator.Type == typeof(string) && values.Type == typeof(string[]))
            return Expression.Call(typeof(LocalFunctions), nameof(LocalFunctions.Join), null, Visit(separator), Visit(values));
        return base.VisitMethodCall(node);
    }

    protected override Expression VisitBinary(BinaryExpression node)
    {
        // WhileThere compares each end plus a tolerance with the other stay's start.
        // SQLite cannot order an unmapped DateTimeOffset function result.
        var end = node.NodeType == ExpressionType.LessThanOrEqual ? node.Right : node.Left;
        if (node.NodeType is ExpressionType.LessThanOrEqual or ExpressionType.GreaterThanOrEqual &&
            end is MethodCallExpression add && add.Method.DeclaringType == typeof(DateTimeOffset) &&
            add.Method.Name == nameof(DateTimeOffset.AddSeconds))
        {
            var start = node.NodeType == ExpressionType.LessThanOrEqual ? node.Left : node.Right;
            return Expression.Call(typeof(LocalFunctions), nameof(LocalFunctions.Overlaps), null,
                Visit(start), Visit(add.Object!), Visit(add.Arguments[0]));
        }
        return base.VisitBinary(node);
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        if (node.Member.Name == nameof(TimeSpan.TotalMilliseconds) &&
            node.Expression is BinaryExpression { NodeType: ExpressionType.Subtract } diff && diff.Left.Type == typeof(DateTimeOffset))
            return Expression.Call(typeof(LocalFunctions), nameof(LocalFunctions.Milliseconds), null, Visit(diff.Left), Visit(diff.Right));
        return base.VisitMember(node);
    }
}

// Let SQLite compare and aggregate the stored UTC ticks in the game-log scope. Returning
// the timestamps as text here would sort all the shifted dates after the integer columns.
internal sealed class LocalFunctions : DbConnectionInterceptor
{
    public static readonly LocalFunctions Instance = new();

    public static bool Overlaps(DateTimeOffset start, DateTimeOffset end, double seconds) => start <= end.AddSeconds(seconds);
    public static double Milliseconds(DateTimeOffset end, DateTimeOffset start) => (end - start).TotalMilliseconds;
    public static string Join(string separator, string[] values) => string.Join(separator, values);

    public override DbConnection ConnectionCreated(ConnectionCreatedEventData eventData, DbConnection connection)
    {
        var sqlite = (SqliteConnection)connection;
        sqlite.CreateFunction<long?, long?, double, bool>("local_overlaps", (start, end, seconds) => start <= end + (long)(seconds * TimeSpan.TicksPerSecond), true);
        sqlite.CreateFunction<long?, long?, double?>("local_ms", (end, start) => (end - start) / (double)TimeSpan.TicksPerMillisecond, true);
        // Search the decoded values: the stored JSON escapes characters such as & and every non-ASCII one.
        sqlite.CreateFunction<string, string?, string?>("local_join", (separator, json) => json is null ? null :
            string.Join(separator, JsonSerializer.Deserialize<string[]>(json, JsonSerializerOptions.Web)!), true);
        // Unmapped raw result types otherwise read a numeric timestamp as a Julian day.
        sqlite.CreateFunction<long?, string?>("utc_iso", ticks => ticks is null ? null :
            new DateTimeOffset(ticks.Value, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture), true);
        return connection;
    }
}
