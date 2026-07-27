using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Jellyfin's OneOrManyExpressionBuilder wraps collections of 4+ values in
/// EF.Parameter(...) to force parameter-based translation. Pomelo 9.0.0's
/// JSON_TABLE-based parameter collection translation is broken (with the EF
/// Core version Jellyfin ships), failing with "Expression '@__p_x' in the SQL
/// tree does not have a type mapping assigned" (e.g. /Items/Resume).
/// This preprocessor strips the EF.Parameter marker so such collections are
/// inlined as IN (...) constants instead - correct on every MySQL/MariaDB,
/// at the cost of per-value-list query compilation (Jellyfin's lists are few
/// and repetitive, so the impact is negligible).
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
                // Unwrap EF.Parameter(x) -> x, letting EF treat x (a captured
                // constant in Jellyfin's usage) as an inlinable constant.
                return Visit(node.Arguments[0]);
            }

            return base.VisitMethodCall(node);
        }
    }
}
