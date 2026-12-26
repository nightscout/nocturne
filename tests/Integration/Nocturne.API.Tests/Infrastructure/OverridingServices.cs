namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>A scope's provider with some services replaced, so a test can observe what the job calls.</summary>
internal sealed class OverridingServices(IServiceProvider inner, Dictionary<Type, object> overrides) : IServiceProvider
{
    public object? GetService(Type serviceType) => overrides.TryGetValue(serviceType, out var one) ? one : inner.GetService(serviceType);

    public sealed class Builder
    {
        private readonly Dictionary<Type, object> _overrides = [];

        public Builder With<T>(T service) where T : class
        {
            _overrides[typeof(T)] = service;
            return this;
        }

        public IServiceProvider On(IServiceProvider inner) => new OverridingServices(inner, _overrides);
    }
}
