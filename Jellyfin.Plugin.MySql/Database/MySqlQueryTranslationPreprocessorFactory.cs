using System;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Jellyfin's JellyfinQueryHelperExtensions wraps its values - scalars and
/// collections alike - in EF.Parameter(...) to keep them out of the SQL text.
/// For collections, EF Core 10 translates EF.Parameter to a single JSON
/// parameter, which Pomelo unpacks with JSON_TABLE; that path is broken
/// (on MariaDB in particular), failing with "Expression '@p' in the SQL tree
/// does not have a type mapping assigned" (e.g. /Items/Resume).
/// This preprocessor rewrites EF.Parameter(collection) to
/// EF.MultipleParameters(collection), translated as IN (@p1, @p2, ...) -
/// correct on every MySQL/MariaDB and still parameterized. Scalar
/// EF.Parameter calls are left alone so they stay parameters.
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
        => new MySqlCollectionParameterQueryTranslationPreprocessor(_dependencies, _relationalDependencies, queryCompilationContext);

    private sealed class MySqlCollectionParameterQueryTranslationPreprocessor : RelationalQueryTranslationPreprocessor
    {
        public MySqlCollectionParameterQueryTranslationPreprocessor(
            QueryTranslationPreprocessorDependencies dependencies,
            RelationalQueryTranslationPreprocessorDependencies relationalDependencies,
            QueryCompilationContext queryCompilationContext)
            : base(dependencies, relationalDependencies, queryCompilationContext)
        {
        }

        public override Expression Process(Expression query)
            => base.Process(new CollectionParameterRewriter().Visit(query));
    }

    private sealed class CollectionParameterRewriter : ExpressionVisitor
    {
        // EF.MultipleParameters is a C# 14 extension member, implemented as
        // the static EFExtensions.MultipleParameters<T>(T) in EF Core Relational.
        private static readonly MethodInfo _multipleParametersMethod =
            typeof(EFExtensions).GetMethod("MultipleParameters", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(nameof(EFExtensions), "MultipleParameters");

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(EF)
                && node.Method.Name == nameof(EF.Parameter)
                && node.Arguments.Count == 1
                && node.Type != typeof(string)
                && node.Type != typeof(byte[])
                && typeof(IEnumerable).IsAssignableFrom(node.Type))
            {
                return Expression.Call(
                    _multipleParametersMethod.MakeGenericMethod(node.Type),
                    Visit(node.Arguments[0]));
            }

            return base.VisitMethodCall(node);
        }
    }
}
