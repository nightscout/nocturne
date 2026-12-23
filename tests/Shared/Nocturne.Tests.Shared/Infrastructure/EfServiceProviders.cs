using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// Fails the test that wastes a service provider EF Core builds for its own use, in every test process
/// that uses this assembly. EF keeps at most <see cref="Limit"/> for a process and refuses the next
/// one, whichever test asks for it, so a class that makes one for each test fails a class that did
/// nothing wrong.
/// </summary>
/// <remarks>
/// Contexts share a provider when EF finds their options equal. Among what it compares are
/// <c>ConfigureWarnings</c>, sensitive data logging, <c>ReplaceService</c> and the instances of
/// <see cref="ISingletonInterceptor"/> (query and materialization interceptors). It does not compare an
/// interceptor of commands, connections, transactions or saves.
/// </remarks>
public static class EfServiceProviders
{
    public const int Limit = 20;

    /// <summary>The providers with options that read the same one class may make.</summary>
    public const int EqualForOneMaker = 2;

    [ModuleInitializer]
    internal static void Watch() => DiagnosticListener.AllListeners.Subscribe(new Listeners());

    /// <summary>
    /// The outermost class of a test project on <paramref name="stack"/>: the test class, and not the
    /// factory or helper it opens its contexts through.
    /// </summary>
    private static string MakerOf(StackTrace stack)
    {
        var type = stack.GetFrames()
            .Select(frame => frame.GetMethod()?.DeclaringType)
            .LastOrDefault(type => type?.Assembly.GetName().Name?.EndsWith(".Tests", StringComparison.Ordinal) == true);
        while (type?.DeclaringType is { } outer)
            type = outer;

        return type is null ? "code with no test class on its stack" : $"{type.Namespace}.{type.Name}";
    }

    private static string Describe(IDictionary<string, string> options) =>
        string.Join(", ", options.OrderBy(option => option.Key, StringComparer.Ordinal)
            .Select(option => $"{option.Key}={option.Value}"));

    private sealed class Listeners : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == DbLoggerCategory.Name)
                listener.Subscribe(new Creations(), name => name == CoreEventId.ServiceProviderDebugInfo.Name);
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }

    /// <summary>
    /// EF raises the event for every provider after the first, inside the call that asked for it and before
    /// it keeps the provider, so a throw reaches the test that asked and uses up nothing.
    /// </summary>
    private sealed class Creations : IObserver<KeyValuePair<string, object?>>
    {
        private static readonly EfServiceProviderLog Log = new();

        public void OnNext(KeyValuePair<string, object?> raised)
        {
            if (raised.Value is ServiceProviderDebugInfoEventData made)
                Log.Admit(
                    MakerOf(new StackTrace()),
                    Describe(made.NewDebugInfo),
                    [.. made.CachedDebugInfos.Select(Describe)]);
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}

/// <summary>Who made each provider of a process, and which one is too many (<see cref="EfServiceProviders"/>).</summary>
public sealed class EfServiceProviderLog
{
    private readonly List<(string Maker, string Options)> _made = [];

    /// <param name="held">
    /// The options of the providers EF already keeps. Threads that ask for one provider at once each build it,
    /// and EF keeps one, so a class is refused only when EF keeps as many as the class may make.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="maker"/> already made its share of providers with these <paramref name="options"/>, or EF
    /// keeps all it allows.
    /// </exception>
    public void Admit(string maker, string options, IReadOnlyList<string> held)
    {
        lock (_made)
        {
            if (_made.Count(made => made == (maker, options)) >= EfServiceProviders.EqualForOneMaker
                && held.Count(kept => kept == options) >= EfServiceProviders.EqualForOneMaker)
                throw new InvalidOperationException(
                    $"{maker} makes EF Core build a service provider for each context, and a process may hold "
                    + $"{EfServiceProviders.Limit}. Use one instance of a query or materialization interceptor, or "
                    + $"an interceptor of commands. See {nameof(EfServiceProviders)}. Options: {options}");

            if (held.Count >= EfServiceProviders.Limit)
                throw new InvalidOperationException(
                    $"EF Core holds the {EfServiceProviders.Limit} service providers a process may have, and {maker} "
                    + $"asks for one more. See {nameof(EfServiceProviders)}. The makers, the first provider left out:"
                    + string.Concat(_made.Select(made => $"\n  {made.Maker}: {made.Options}"))
                    + $"\nRefused: {options}");

            _made.Add((maker, options));
        }
    }
}
