using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Jellyfin's OneOrManyExpressionBuilder wraps collections of 4+ values in
/// EF.Parameter(...) to force parameter-based translation. In EF Core 10
/// that marker selects the single-JSON-array-parameter strategy
/// (IN (SELECT ... FROM OPENJSON(@p)) and the provider's equivalent), which
/// the MySQL provider cannot translate for Jellyfin's queries - it fails
/// with "Expression '@p_x' in the SQL tree does not have a type mapping
/// assigned" (e.g. /Items/Resume).
/// Stripping the marker lets EF Core use its default IN (@p1, @p2, ...)
/// translation instead, which the provider handles natively. The values
/// stay parameterized, so this costs nothing in plan-cache churn.
/// </summary>
internal sealed class MySqlQueryTranslationPreprocessorFactory : IQueryTranslationPreprocessorFactory
{
    private readonly QueryTranslationPreprocessorDependencies _dependencies;
    private readonly RelationalQueryTranslationPreprocessorDependencies _relationalDependencies;

    public MySqlQueryTranslationPreprocessorFactory(
        QueryTranslationPreprocessorDependencies dependencies,
        RelationalQueryTranslationPreprocessorDependencies relationalDependencies)
    {
        _dependencies = dependencies;
        _relationalDependencies = relationalDependencies;
    }

    public QueryTranslationPreprocessor Create(QueryCompilationContext queryCompilationContext)
        => new MySqlParameterInliningQueryTranslationPreprocessor(_dependencies, _relationalDependencies, queryCompilationContext);

    private sealed class MySqlParameterInliningQueryTranslationPreprocessor : RelationalQueryTranslationPreprocessor
    {
        public MySqlParameterInliningQueryTranslationPreprocessor(
            QueryTranslationPreprocessorDependencies dependencies,
            RelationalQueryTranslationPreprocessorDependencies relationalDependencies,
            QueryCompilationContext queryCompilationContext)
            : base(dependencies, relationalDependencies, queryCompilationContext)
        {
        }

        public override Expression Process(Expression query)
            => base.Process(new EfParameterStripper().Visit(query));
    }

    private sealed class EfParameterStripper : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(EF)
                && node.Method.Name == nameof(EF.Parameter)
                && node.Arguments.Count == 1)
            {
                // Unwrap EF.Parameter(x) -> x, so EF Core 10 picks its default
                // multiple-parameter IN (...) translation.
                return Visit(node.Arguments[0]);
            }

            return base.VisitMethodCall(node);
        }
    }
}
