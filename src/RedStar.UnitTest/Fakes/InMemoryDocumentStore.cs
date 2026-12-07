using System.Collections;
using System.Reflection;

using Marten;

namespace RedStar.UnitTest.Fakes;

/// <summary>
/// An in-memory stand-in for Marten's <see cref="IDocumentStore"/>: every document inserted through a session
/// opened from it lands in <see cref="Documents"/> once that session's <c>SaveChangesAsync</c> runs. Built on
/// <see cref="DispatchProxy"/> because <see cref="IDocumentStore"/>/<see cref="IDocumentSession"/> are far too
/// large to hand-implement; only the members <c>RedStar.Base.Persistence.DbAIContextProvider</c> uses are
/// supported (opening any session, <c>Insert</c>/<c>Store</c>, <c>SaveChangesAsync</c>, disposal) and anything
/// else throws <see cref="NotSupportedException"/> so a test can't silently pass against an unmodeled call.
/// </summary>
internal static class InMemoryDocumentStore
{
    public static (IDocumentStore Store, IReadOnlyList<object> Documents) Create()
    {
        var documents = new List<object>();
        var store = DispatchProxy.Create<IDocumentStore, StoreProxy>();
        ((StoreProxy)(object)store).Documents = documents;
        return (store, documents);
    }

    public static IReadOnlyList<T> OfType<T>(this IReadOnlyList<object> documents) =>
        Enumerable.OfType<T>(documents).ToList();

    public class StoreProxy : DispatchProxy
    {
        internal List<object> Documents { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IDocumentStore.LightweightSession):
                case nameof(IDocumentStore.IdentitySession):
                case nameof(IDocumentStore.DirtyTrackedSession):
                case nameof(IDocumentStore.OpenSession):
                    var session = DispatchProxy.Create<IDocumentSession, SessionProxy>();
                    ((SessionProxy)(object)session).Committed = Documents;
                    return session;
                case nameof(IDisposable.Dispose):
                    return null;
                case nameof(IAsyncDisposable.DisposeAsync):
                    return ValueTask.CompletedTask;
                default:
                    throw new NotSupportedException($"{nameof(InMemoryDocumentStore)} does not model IDocumentStore.{targetMethod.Name}.");
            }
        }
    }

    public class SessionProxy : DispatchProxy
    {
        private readonly List<object> _pending = [];

        internal List<object> Committed { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case "Insert":
                case "Store":
                    foreach (var arg in args!)
                    {
                        if (arg is IEnumerable many and not string)
                        {
                            _pending.AddRange(many.Cast<object>());
                        }
                        else if (arg is not null)
                        {
                            _pending.Add(arg);
                        }
                    }
                    return null;
                case "SaveChanges":
                    Commit();
                    return null;
                case "SaveChangesAsync":
                    Commit();
                    return Task.CompletedTask;
                case nameof(IDisposable.Dispose):
                    return null;
                case nameof(IAsyncDisposable.DisposeAsync):
                    return ValueTask.CompletedTask;
                default:
                    throw new NotSupportedException($"{nameof(InMemoryDocumentStore)} does not model IDocumentSession.{targetMethod.Name}.");
            }
        }

        private void Commit()
        {
            Committed.AddRange(_pending);
            _pending.Clear();
        }
    }
}
