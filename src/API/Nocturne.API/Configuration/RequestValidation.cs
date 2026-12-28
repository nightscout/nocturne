using FluentValidation;
using FluentValidation.AspNetCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.Extensions.Options;

namespace Nocturne.API.Configuration;

public static class RequestValidation
{
    /// <summary>
    /// Validates a bound body with the <see cref="IValidator{T}"/> registered for its type. MVC still passes over
    /// what has no rule, which it does not do with FluentValidation's own provider: that one cannot say which
    /// types it has rules for.
    /// </summary>
    public static IServiceCollection AddRequestValidation(this IServiceCollection services)
    {
        services.AddFluentValidationAutoValidation();
        services.AddValidatorsFromAssemblyContaining<Program>();
        services.AddTransient<IConfigureOptions<MvcOptions>, NameTypesWithRules>();
        return services;
    }

    private sealed class NameTypesWithRules(IServiceProviderIsService registered) : IConfigureOptions<MvcOptions>
    {
        public void Configure(MvcOptions options)
        {
            var providers = options.ModelValidatorProviders;
            for (var i = 0; i < providers.Count; i++)
            {
                if (providers[i] is FluentValidationModelValidatorProvider fluent)
                    providers[i] = new RegisteredRules(fluent, registered);
            }

            options.ModelMetadataDetailsProviders.Add(new ConstructorParameterRules());
        }
    }

    private sealed class RegisteredRules(IModelValidatorProvider fluent, IServiceProviderIsService registered)
        : IMetadataBasedModelValidatorProvider
    {
        public void CreateValidators(ModelValidatorProviderContext context) => fluent.CreateValidators(context);

        public bool HasValidators(Type modelType, IList<object> validatorMetadata) =>
            modelType is { IsByRefLike: false, IsPointer: false, IsByRef: false, ContainsGenericParameters: false }
            && modelType != typeof(void)
            && registered.IsService(typeof(IValidator<>).MakeGenericType(modelType));
    }

    /// <summary>
    /// Takes the attributes off a property that a record declares in its constructor, where MVC reads those of the
    /// parameter. MVC throws for a <c>[property: ...]</c> one once it knows which types have rules, and such an
    /// attribute describes the property in the API document only.
    /// </summary>
    private sealed class ConstructorParameterRules : IValidationMetadataProvider
    {
        public void CreateValidationMetadata(ValidationMetadataProviderContext context)
        {
            if (context.Key is { MetadataKind: ModelMetadataKind.Property, ContainerType: { } container, Name: { } name }
                && container.GetMethod("<Clone>$") is not null
                && container.GetConstructors() is [var constructor]
                && constructor.GetParameters().Any(p => p.Name == name && p.ParameterType == context.Key.ModelType))
                context.ValidationMetadata.ValidatorMetadata.Clear();
        }
    }
}
