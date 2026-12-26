// Copyright (c) MudBlazor 2021
// MudBlazor licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis.CSharp;

namespace MudBlazor.Analyzers;

/// <summary>
/// Reports <c>MUD0005</c> when <c>Validation</c> on <c>MudFormComponent&lt;T, U&gt;</c> or <c>MudForm</c>
/// is passed an unsupported type that will be silently ignored at runtime, or when model-based validation
/// is used on a form input without setting <c>For</c>. Also checks single-argument form validators
/// that expect the model when every known recipient has the same incompatible field type.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MudFormValidationAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "MUD0005";
    public const string ClassNamePropertyKey = "ClassName";
    public const string ComponentNamePropertyKey = "ComponentName";
    public const string ReasonKindPropertyKey = "ReasonKind";
    public const string ExpectedValueTypePropertyKey = "ExpectedValueType";
    public const string ActualValidatorTypePropertyKey = "ActualValidatorType";

    public const string UnsupportedTypeReasonKind = "UnsupportedType";
    public const string MissingForReasonKind = "MissingFor";
    public const string ModelAsFieldReasonKind = "ModelAsField";

    private const string Category = "Usage";

    private static readonly LocalizableString _title = new LocalizableResourceString(nameof(Resources.MUD0005Title), Resources.ResourceManager, typeof(Resources));
    private static readonly LocalizableString _messageFormat = new LocalizableResourceString(nameof(Resources.MUD0005MessageFormat), Resources.ResourceManager, typeof(Resources));
    private static readonly LocalizableString _description = new LocalizableResourceString(nameof(Resources.MUD0005Description), Resources.ResourceManager, typeof(Resources));
    private static readonly LocalizableString _helpLinkUrl = new LocalizableResourceString(nameof(Resources.HelpLinkUrl), Resources.ResourceManager, typeof(Resources));

    public static readonly DiagnosticDescriptor Descriptor = new(
        id: DiagnosticId,
        title: _title,
        messageFormat: _messageFormat,
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _description,
        helpLinkUri: _helpLinkUrl.ToString());

    private static readonly ImmutableArray<DiagnosticDescriptor> _supportedDiagnostics = ImmutableArray.Create(Descriptor);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => _supportedDiagnostics;

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(ctx =>
        {
            var analyzerContext = new AnalyzerContext(ctx.Compilation);
            if (analyzerContext.IsValid)
            {
                ctx.RegisterOperationAction(analyzerContext.AnalyzeBlock, OperationKind.Block);
            }
        });
    }

    private sealed class FormFields
    {
        public ITypeSymbol? FieldType { get; private set; }
        public bool Uncertain { get; set; }

        public void Observe(Field field)
        {
            // MudForm only supplies its validator to controls with For. An explicit field
            // validator can take precedence when OverrideFieldValidation is false.
            if (field.HasSplat)
                Uncertain = true;
            if (field.For is null)
                return;

            if (field.For is not IAnonymousFunctionOperation || field.Validation is not null
                || field.ValueType is null or IDynamicTypeSymbol || RazorRenderTreeHelper.IsUnresolved(field.ValueType)
                || (FieldType is not null && !FieldType.IsEqualTo(field.ValueType)))
                Uncertain = true;

            FieldType = field.ValueType;
        }
    }

    private sealed class Field(INamedTypeSymbol component, ITypeSymbol? valueType)
    {
        public INamedTypeSymbol Component { get; } = component;
        public ITypeSymbol? ValueType { get; } = valueType;
        public bool IsForm => ValueType is null;
        public ITypeSymbol? Model { get; set; }
        public IOperation? For { get; set; }
        public IOperation? Validation { get; set; }
        public bool HasSplat { get; set; }
        public bool OverridesFieldValidation { get; set; } = true;
        public FormFields? Fields { get; set; }
    }

    private sealed class AnalyzerContext
    {
        private readonly Compilation _compilation;
        private readonly INamedTypeSymbol? _componentBase;
        private readonly INamedTypeSymbol? _builder;
        private readonly INamedTypeSymbol? _input;
        private readonly INamedTypeSymbol? _form;
        private readonly INamedTypeSymbol? _validationAttribute;
        private readonly INamedTypeSymbol? _func;
        private readonly ITypeSymbol[] _results;
        private readonly ITypeSymbol[] _pathValidators;
        private readonly ConcurrentDictionary<INamedTypeSymbol, ITypeSymbol?> _valueTypes = new(SymbolEqualityComparer.IncludeNullability);
        private readonly ConcurrentDictionary<IMethodSymbol, (INamedTypeSymbol? Component, int Validation, int For, bool Splat)> _inference = new(SymbolEqualityComparer.IncludeNullability);

        public AnalyzerContext(Compilation compilation)
        {
            _compilation = compilation;
            _componentBase = compilation.GetBestTypeByMetadataName("Microsoft.AspNetCore.Components.ComponentBase");
            _builder = compilation.GetBestTypeByMetadataName("Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder");
            _input = compilation.GetBestTypeByMetadataName("MudBlazor.MudFormComponent`2");
            _form = compilation.GetBestTypeByMetadataName("MudBlazor.MudForm");
            _validationAttribute = compilation.GetBestTypeByMetadataName("System.ComponentModel.DataAnnotations.ValidationAttribute");
            _func = compilation.GetBestTypeByMetadataName("System.Func`2");
            var pathFunc = compilation.GetBestTypeByMetadataName("System.Func`3");
            var task = compilation.GetBestTypeByMetadataName("System.Threading.Tasks.Task`1");
            var text = compilation.GetSpecialType(SpecialType.System_String);
            var boolean = compilation.GetSpecialType(SpecialType.System_Boolean);
            var messages = compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T).Construct(text);
            var model = compilation.GetSpecialType(SpecialType.System_Object);

            // Match the runtime delegate checks in MudFormComponent.ValidateValue, including variance.
            _results = task is null ? [] : [boolean, text, messages, task.Construct(boolean), task.Construct(text), task.Construct(messages)];
            _pathValidators = pathFunc is null || task is null ? [] :
                [pathFunc.Construct(model, text, messages), pathFunc.Construct(model, text, task.Construct(messages))];
        }

        public bool IsValid => _componentBase is not null && _builder is not null && _input is not null
            && _form is not null && _func is not null && _pathValidators.Length != 0;

        public void AnalyzeBlock(OperationAnalysisContext context)
        {
            if (!RazorRenderTreeHelper.HasAncestorBlock(context.Operation)
                && context.ContainingSymbol.ContainingType is { } type && type.IsOrInheritFrom(_componentBase))
                VisitBlock(context, (IBlockOperation)context.Operation, null);
        }

        private void VisitBlock(OperationAnalysisContext context, IBlockOperation block, FormFields? fields)
        {
            Field? field = null;
            foreach (var statement in block.Operations)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (statement is not IExpressionStatementOperation { Operation: IInvocationOperation call })
                {
                    // Conditions and loops change the set of fields that inherit a form validator.
                    if (fields is not null && statement is not IReturnOperation { IsImplicit: true })
                        fields.Uncertain = true;
                    VisitNestedBlocks(context, statement, null);
                    continue;
                }

                var method = call.TargetMethod;
                if (method.ContainingType.IsEqualTo(_builder))
                {
                    if (method.Name == "OpenComponent")
                    {
                        field = Open(method.TypeArguments.FirstOrDefault() as INamedTypeSymbol, fields);
                    }
                    else if (method.Name == "CloseComponent")
                    {
                        if (field is not null)
                            Check(context, field, fields);
                        field = null;
                    }
                    else if (method.Name == "AddMultipleAttributes" && field is not null)
                    {
                        field.HasSplat = true;
                    }
                    else if (TryGetAttribute(call, out var name, out var value))
                    {
                        if (name.Equals("ChildContent", StringComparison.OrdinalIgnoreCase))
                        {
                            var children = GetChildFields(context, field, fields);
                            if (children is not null && value is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation })
                                children.Uncertain = true;
                            VisitNestedBlocks(context, value, children);
                        }
                        else
                        {
                            if (field is not null)
                            {
                                if (name.Equals("Validation", StringComparison.OrdinalIgnoreCase))
                                    field.Validation = value;
                                else if (name.Equals("For", StringComparison.OrdinalIgnoreCase))
                                    field.For = value;
                                else if (name.Equals("Model", StringComparison.OrdinalIgnoreCase))
                                    field.Model = value.Type;
                                else if (name.Equals("OverrideFieldValidation", StringComparison.OrdinalIgnoreCase))
                                    field.OverridesFieldValidation = value.ConstantValue is { HasValue: true, Value: true };
                            }

                            VisitNestedBlocks(context, value, null);
                        }
                    }
                    else
                    {
                        if (fields is not null && method.Name == "AddContent" && method.Parameters.Length > 1
                            && method.Parameters[1].Type.TypeKind == TypeKind.Delegate)
                            fields.Uncertain = true;
                        VisitNestedBlocks(context, call, null);
                    }
                }
                else
                {
                    if (RazorRenderTreeHelper.IsTypeInferenceMethod(method, _builder))
                        CheckInferred(context, call, fields);
                    else if (fields is not null)
                        fields.Uncertain = true;

                    VisitNestedBlocks(context, call, null);
                }
            }
        }

        private void VisitNestedBlocks(OperationAnalysisContext context, IOperation operation, FormFields? fields)
        {
            if (operation is IBlockOperation block)
            {
                VisitBlock(context, block, fields);
                return;
            }

            foreach (var child in operation.ChildOperations)
                VisitNestedBlocks(context, child, fields);
        }

        private static bool TryGetAttribute(IInvocationOperation call, out string name, out IOperation value)
        {
            if (call.TargetMethod.Name is "AddComponentParameter" or "AddAttribute" && call.Arguments.Length >= 3
                && call.Arguments[1].Value.ConstantValue is { HasValue: true, Value: string key })
            {
                name = key;
                value = Unwrap(call.Arguments[2].Value);
                return true;
            }

            name = string.Empty;
            value = call;
            return false;
        }

        private static IOperation Unwrap(IOperation value)
        {
            while (true)
            {
                switch (value)
                {
                    case IConversionOperation { OperatorMethod: null } conversion:
                        value = conversion.Operand;
                        break;
                    case IParenthesizedOperation parentheses:
                        value = parentheses.Operand;
                        break;
                    case IInvocationOperation { TargetMethod.Name: "TypeCheck", TargetMethod.ContainingType.Name: "RuntimeHelpers", Arguments.Length: 1 } check:
                        value = check.Arguments[0].Value;
                        break;
                    default:
                        return value;
                }
            }
        }

        private void CheckInferred(OperationAnalysisContext context, IInvocationOperation call, FormFields? fields)
        {
            // The helper names the attributes. Its arguments at the call site carry the
            // concrete delegate types and source locations.
            var method = call.TargetMethod;
            if (!_inference.TryGetValue(method, out var info))
            {
                var component = RazorRenderTreeHelper.GetInferredComponent(context, method, _builder, out var block);
                info = (component, -1, -1, false);
                if (block is not null)
                {
                    foreach (var statement in block.Operations)
                    {
                        if (statement is not IExpressionStatementOperation { Operation: IInvocationOperation add }
                            || !add.TargetMethod.ContainingType.IsEqualTo(_builder))
                            continue;

                        if (add.TargetMethod.Name == "AddMultipleAttributes")
                            info.Splat = true;

                        if (TryGetAttribute(add, out var name, out var value) && value is IParameterReferenceOperation parameter)
                        {
                            if (name.Equals("Validation", StringComparison.OrdinalIgnoreCase))
                                info.Validation = parameter.Parameter.Ordinal;
                            else if (name.Equals("For", StringComparison.OrdinalIgnoreCase))
                                info.For = parameter.Parameter.Ordinal;
                        }
                    }
                }

                _inference.TryAdd(method, info);
            }

            var field = Open(info.Component, fields);
            if (field is null)
                return;

            field.HasSplat = info.Splat;
            foreach (var argument in call.Arguments)
            {
                if (argument.Parameter?.Ordinal == info.Validation)
                    field.Validation = Unwrap(argument.Value);
                else if (argument.Parameter?.Ordinal == info.For)
                    field.For = Unwrap(argument.Value);
            }

            Check(context, field, fields);
        }

        private Field? Open(INamedTypeSymbol? component, FormFields? fields)
        {
            if (component.IsEqualTo(_form))
                return new Field(component!, null);

            if (component is not null && _valueTypes.GetOrAdd(component, GetValueType) is { } type)
            {
                if (fields is not null && (component.Name == "MudRadio" || !component.ContainingAssembly.IsEqualTo(_input?.ContainingAssembly)))
                    fields.Uncertain = true;
                return new Field(component, type);
            }

            // Unknown wrappers may supply their own form or register additional fields.
            if (fields is not null && (component is null || !component.ContainingAssembly.IsEqualTo(_form?.ContainingAssembly)
                || component.Name is not ("MudGrid" or "MudItem" or "MudStack" or "MudPaper" or "MudContainer"
                    or "MudCard" or "MudCardContent" or "MudCardActions" or "MudSpacer" or "MudButton" or "MudText")))
                fields.Uncertain = true;

            return null;
        }

        private ITypeSymbol? GetValueType(INamedTypeSymbol component)
        {
            for (var current = component; current is not null; current = current.BaseType)
            {
                if (current.OriginalDefinition.IsEqualTo(_input))
                    return current.TypeArguments[0];

                // A custom input can implement its own validator formats.
                if (!current.ContainingAssembly.IsEqualTo(_input?.ContainingAssembly)
                    && current.GetMembers("ValidateValue").Any(m => m is IMethodSymbol { IsOverride: true, Parameters.Length: 0 }))
                    return null;
            }

            return null;
        }

        private FormFields? GetChildFields(OperationAnalysisContext context, Field? field, FormFields? enclosing)
        {
            if (field is null)
                return enclosing;

            // Inputs can suppress child registration. Nested forms own their controls.
            if (!field.IsForm)
            {
                if (enclosing is not null)
                    enclosing.Uncertain = true;
                return null;
            }

            // MudNumericField supplies its own validator when the form leaves field validators in place.
            if (!field.OverridesFieldValidation || field.HasSplat || field.Model is not INamedTypeSymbol model || model.IsObject()
                || field.Validation?.Type is not INamedTypeSymbol { TypeArguments.Length: 2 } validator
                || !validator.OriginalDefinition.IsEqualTo(_func) || !validator.TypeArguments[0].IsEqualTo(model)
                || !IsKnownDelegateCreation(field.Validation, context.CancellationToken))
                return null;

            field.Fields = new FormFields();
            return field.Fields;
        }

        private void Check(OperationAnalysisContext context, Field field, FormFields? fields)
        {
            if (!field.IsForm)
                fields?.Observe(field);

            if (field.HasSplat || field.Validation?.Type is not { } validator || validator.IsObject()
                || validator.TypeKind is TypeKind.Dynamic or TypeKind.Interface
                || validator.SpecialType is SpecialType.System_Delegate or SpecialType.System_MulticastDelegate
                || RazorRenderTreeHelper.IsUnresolved(validator) || validator.IsOrInheritFrom(_validationAttribute)
                || _validationAttribute?.BaseType.IsEqualTo(validator) == true
                || field.Validation.ConstantValue is { HasValue: true, Value: null })
                return;

            var actual = validator.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            var name = field.Component.Name;
            var input = field.ValueType;
            if (_pathValidators.Any(target => Matches(validator, target)))
            {
                if (!field.IsForm && (field.For is null || field.For.ConstantValue is { HasValue: true, Value: null }))
                    Report(MissingForReasonKind, input, nameof(Resources.MUD0005MissingForReason), name);
                return;
            }

            if (input is not null && (input is IDynamicTypeSymbol || RazorRenderTreeHelper.IsUnresolved(input)))
                return;

            if (validator is INamedTypeSymbol { TypeArguments.Length: 2 } func && func.OriginalDefinition.IsEqualTo(_func))
            {
                // A form may deliberately validate just one field type in a mixed form.
                var argument = input ?? func.TypeArguments[0];
                if (Accepts(func, argument))
                {
                    if (field.Fields is { Uncertain: false, FieldType: { } type } && !Accepts(func, type))
                        Report(ModelAsFieldReasonKind, type, nameof(Resources.MUD0005ModelAsFieldReason), actual, type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                    return;
                }

                // A reference can contain a more general input or a more specific result at runtime.
                if (((argument.IsReferenceType && func.TypeArguments[0].IsReferenceType)
                     || (argument.IsEqualTo(func.TypeArguments[0]) && func.TypeArguments[1] is { IsReferenceType: true, IsSealed: false }))
                    && !IsKnownDelegateCreation(field.Validation, context.CancellationToken))
                    return;
            }

            if (_pathValidators.Any(target => Matches(target, validator))
                && !IsKnownDelegateCreation(field.Validation, context.CancellationToken))
                return;

            if (input is null)
                Report(UnsupportedTypeReasonKind, null, nameof(Resources.MUD0005UnsupportedFormTypeReason), actual);
            else
                Report(UnsupportedTypeReasonKind, input, nameof(Resources.MUD0005UnsupportedFieldTypeReason), name, input.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), actual);

            void Report(string kind, ITypeSymbol? expected, string resource, params string[] args)
            {
                var location = field.Validation.Syntax.GetLocation();
                var properties = ImmutableDictionary.CreateBuilder<string, string?>();
                properties.Add(ClassNamePropertyKey, context.ContainingSymbol.ContainingType.ToDisplayString());
                properties.Add(ComponentNamePropertyKey, name);
                properties.Add(ReasonKindPropertyKey, kind);
                properties.Add(ActualValidatorTypePropertyKey, actual);
                if (expected is not null)
                    properties.Add(ExpectedValueTypePropertyKey, expected.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));

                var reason = new LocalizableResourceString(resource, Resources.ResourceManager, typeof(Resources), args);
                context.ReportDiagnostic(Diagnostic.Create(Descriptor, location, properties.ToImmutable(), name, reason));
            }
        }

        private bool Accepts(ITypeSymbol validator, ITypeSymbol argument) =>
            _results.Any(result => Matches(validator, _func!.Construct(argument, result)));

        private bool Matches(ITypeSymbol source, ITypeSymbol target)
        {
            var conversion = _compilation.ClassifyConversion(source, target);
            return conversion.IsIdentity || (conversion.IsImplicit && conversion.IsReference);
        }

        private static bool IsKnownDelegateCreation(IOperation value, CancellationToken cancellationToken)
        {
            // A Func<Model, ...> reference can hold a contravariant Func<object, ...> at runtime.
            if (value is IDelegateCreationOperation)
            {
                return true;
            }

            return value is IFieldReferenceOperation { Field: { IsReadOnly: true, DeclaringSyntaxReferences.Length: 1 } field }
                && field.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is VariableDeclaratorSyntax
                {
                    Initializer.Value: AnonymousFunctionExpressionSyntax
                };
        }
    }
}
