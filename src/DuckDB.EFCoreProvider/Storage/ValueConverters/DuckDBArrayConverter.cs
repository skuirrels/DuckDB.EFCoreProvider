using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using static System.Linq.Expressions.Expression;

namespace DuckDB.EFCoreProvider.Storage.ValueConverters;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
public class DuckDBArrayConverter<TModelCollection, TConcreteModelCollection, TProviderCollection>
    : ValueConverter<TModelCollection, TProviderCollection>
    where TModelCollection : IEnumerable
    where TConcreteModelCollection : IEnumerable
    where TProviderCollection : IEnumerable
{
    // Set only when dynamic code is unavailable (NativeAOT). The converter then copies collections with ordinary
    // generic code instead of compiling or interpreting the looping expression tree.
    private readonly Func<TModelCollection, TProviderCollection>? _copyToProvider;
    private readonly Func<TProviderCollection, TModelCollection>? _copyFromProvider;
    private readonly Func<object?, object?>? _copyToProviderUntyped;
    private readonly Func<object?, object?>? _copyFromProviderUntyped;

    public virtual ValueConverter? ElementConverter { get; }

    public DuckDBArrayConverter()
        : this(elementConverter: null)
    {
    }

    public DuckDBArrayConverter(ValueConverter? elementConverter)
        : base(
            ConversionExpression<TModelCollection, TProviderCollection, TProviderCollection>(elementConverter, toProvider: true),
            ConversionExpression<TProviderCollection, TModelCollection, TConcreteModelCollection>(elementConverter, toProvider: false)
#if NET11_0_OR_GREATER
            // Both expressions already preserve null. Declaring this also keeps EF11's JSON-string
            // collection materializer from intercepting native DuckDB LIST/ARRAY conversions.
            , convertsNulls: true
#endif
        )
    {
        var modelElementType = typeof(TModelCollection).TryGetElementType(typeof(IEnumerable<>));
        var providerElementType = typeof(TProviderCollection).TryGetElementType(typeof(IEnumerable<>));

        if (modelElementType is null || providerElementType is null)
        {
            throw new ArgumentException("Can only convert between arrays");
        }

        if (elementConverter is not null)
        {
            if (modelElementType.UnwrapNullableType() != elementConverter.ModelClrType.UnwrapNullableType())
            {
                throw new ArgumentException($"The element's value converter model type ({elementConverter.ModelClrType}) doesn't match the array's ({modelElementType})");
            }

            if (providerElementType.UnwrapNullableType() != elementConverter.ProviderClrType.UnwrapNullableType())
            {
                throw new ArgumentException($"The element's value converter provider type ({elementConverter.ProviderClrType}) doesn't match the array's ({providerElementType})");
            }
        }

        ElementConverter = elementConverter;

        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            var convertToProvider = ElementConversion(elementConverter, toProvider: true);
            var convertFromProvider = ElementConversion(elementConverter, toProvider: false);
            var copyToProvider = _copyToProvider =
                input => CopyCollection<TModelCollection, TProviderCollection, TProviderCollection>(input, convertToProvider);
            var copyFromProvider = _copyFromProvider =
                input => CopyCollection<TProviderCollection, TModelCollection, TConcreteModelCollection>(input, convertFromProvider);
            _copyToProviderUntyped = value => value is null ? null : copyToProvider((TModelCollection)value);
            _copyFromProviderUntyped = value => value is null ? null : copyFromProvider((TProviderCollection)value);
        }
    }

    /// <inheritdoc />
    public override Func<TModelCollection, TProviderCollection> ConvertToProviderTyped
        => _copyToProvider ?? base.ConvertToProviderTyped;

    /// <inheritdoc />
    public override Func<TProviderCollection, TModelCollection> ConvertFromProviderTyped
        => _copyFromProvider ?? base.ConvertFromProviderTyped;

    /// <inheritdoc />
    public override Func<object?, object?> ConvertToProvider
        => _copyToProviderUntyped ?? base.ConvertToProvider;

    /// <inheritdoc />
    public override Func<object?, object?> ConvertFromProvider
        => _copyFromProviderUntyped ?? base.ConvertFromProvider;

    // The looping expression tree reflects over the collection types' members, which trimming removes, so without
    // dynamic code the expression is a call to the same copy the typed delegates use. The C# compiler emits that
    // expression tree with metadata tokens, so it needs no member lookup by name.
    private static Expression<Func<TInput, TOutput>> ConversionExpression<TInput, TOutput, TConcreteOutput>(
        ValueConverter? elementConverter,
        bool toProvider)
    {
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            return ArrayConversionExpression<TInput, TOutput, TConcreteOutput>(
                toProvider ? elementConverter?.ConvertToProviderExpression : elementConverter?.ConvertFromProviderExpression);
        }

        var convertElement = ElementConversion(elementConverter, toProvider);
        return input => CopyCollection<TInput, TOutput, TConcreteOutput>(input, convertElement);
    }

    private static Func<object?, object?>? ElementConversion(ValueConverter? elementConverter, bool toProvider)
        => elementConverter is null
            ? null
            : toProvider
                ? value => elementConverter.ConvertToProvider(value)
                : value => elementConverter.ConvertFromProvider(value);

    // Copies element by element through the non-generic collection interfaces. Elements are boxed, which the
    // expression-tree path avoids, but nothing here needs code generated at run time. Elements are written straight
    // into the output; only an array built from a source of unknown length is buffered first.
    internal static TOutput CopyCollection<TInput, TOutput, TConcreteOutput>(TInput input, Func<object?, object?>? convertElement)
    {
        if (input is null)
        {
            return default!;
        }

        var source = (IEnumerable)input;
        if (typeof(TConcreteOutput).IsArray)
        {
            if (source is ICollection collection)
            {
                return (TOutput)(object)ToArray(collection, convertElement);
            }

            var buffer = new List<object?>();
            foreach (var element in source)
            {
                buffer.Add(Convert(element, convertElement));
            }

            return (TOutput)(object)ToArray(buffer, convertElement: null);
        }

        // Activator.CreateInstance<T>() is resolved when this generic method is compiled, so it needs no reflection
        // metadata; a reflection lookup of the constructor could be trimmed away.
        object? output;
        try
        {
            output = Activator.CreateInstance<TConcreteOutput>();
        }
        catch (MissingMethodException)
        {
            output = null;
        }

        if (output is not IList { IsReadOnly: false, IsFixedSize: false } list)
        {
            throw new NotSupportedException(
                $"Collection type '{typeof(TConcreteOutput)}' cannot be materialized without dynamic code. "
                + "Use an array or a list type with a public parameterless constructor when publishing with NativeAOT.");
        }

        foreach (var element in source)
        {
            list.Add(Convert(element, convertElement));
        }

        return (TOutput)output;

        static object? Convert(object? element, Func<object?, object?>? convertElement)
            => element is null || convertElement is null ? element : convertElement(element);

        static Array ToArray(ICollection elements, Func<object?, object?>? convertElement)
        {
            var array = Array.CreateInstanceFromArrayType(typeof(TConcreteOutput), elements.Count);
            var index = 0;
            foreach (var element in elements)
            {
                array.SetValue(Convert(element, convertElement), index++);
            }

            return array;
        }
    }

    private static Expression<Func<TInput, TOutput>> ArrayConversionExpression<TInput, TOutput, TConcreteOutput>(LambdaExpression? elementConversionExpression)
    {
        var inputElementType = typeof(TInput).IsArray
            ? typeof(TInput).GetElementType()
            : typeof(TInput).TryGetElementType(typeof(IEnumerable<>));

        var outputElementType = typeof(TOutput).IsArray
            ? typeof(TOutput).GetElementType()
            : typeof(TOutput).TryGetElementType(typeof(IEnumerable<>));

        if (inputElementType is null || outputElementType is null)
        {
            throw new ArgumentException("Both TInput and TOutput must be arrays or IList<T>");
        }

        if (elementConversionExpression is not null && inputElementType.IsNullableType() && outputElementType.IsNullableType())
        {
            var p = Parameter(inputElementType, "foo");
            elementConversionExpression = Lambda(
                Condition(
                    Equal(p, Constant(null, inputElementType)),
                    Constant(null, outputElementType),
                    Convert(
                        Invoke(
                            elementConversionExpression,
                            elementConversionExpression.Parameters[0].Type.IsNullableType()
                                ? p
                                : Convert(p, inputElementType.UnwrapNullableType())),
                        outputElementType)),
                p);
        }

        var input = Parameter(typeof(TInput), "input");
        var convertedInput = input;
        var output = Parameter(typeof(TConcreteOutput), "result");
        var lengthVariable = Variable(typeof(int), "length");

        var expressions = new List<Expression>();
        var variables = new List<ParameterExpression> { output, lengthVariable };

        Expression getInputLength;
        Func<Expression, Expression>? indexer;
        var inputInterfaces = input.Type.GetInterfaces();

        switch (input.Type)
        {
            case { IsArray: true }:
                getInputLength = ArrayLength(input);
                indexer = i => ArrayAccess(input, i);
                break;

            case { IsGenericType: true } when inputInterfaces.Append(input.Type).Any(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>)):
                {
                    getInputLength = Property(
                        input,
                        input.Type.GetProperty("Count")
                        ?? typeof(ICollection<>).MakeGenericType(input.Type.GetGenericArguments()[0]).GetProperty("Count")!);
                    indexer = null;
                    break;
                }

            case { IsGenericType: true } when inputInterfaces.Append(input.Type).Any(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)):
                {
                    convertedInput = Variable(typeof(List<>).MakeGenericType(inputElementType), "convertedInput");
                    variables.Add(convertedInput);
                    expressions.Add(
                        Assign(
                            convertedInput,
                            Call(typeof(Enumerable).GetMethod(nameof(Enumerable.ToList))!.MakeGenericMethod(inputElementType), input)));
                    getInputLength = Property(convertedInput, convertedInput.Type.GetProperty("Count")!);
                    indexer = i => Property(convertedInput, convertedInput.Type.FindIndexerProperty()!, i);
                    break;
                }

            default:
                throw new NotSupportedException($"Array value converter input type must be an IEnumerable, but is {typeof(TInput)}");
        }

        Expression? instantiateOutput = typeof(TConcreteOutput) switch
        {
            var t when t.IsArray => NewArrayBounds(outputElementType, lengthVariable),
            var t when typeof(TConcreteOutput).GetConstructor([typeof(int)]) is ConstructorInfo ctorWithLength => New(ctorWithLength, lengthVariable),
            var t when typeof(TConcreteOutput).GetConstructor([]) is not null => New(typeof(TConcreteOutput)),

            _ => null
        };

        if (instantiateOutput is null)
        {
            var collectionConstructor = typeof(TConcreteOutput).GetConstructor([typeof(IList<>).MakeGenericType(outputElementType)])
                ?? typeof(TConcreteOutput).GetConstructor([typeof(IEnumerable<>).MakeGenericType(outputElementType)]);
            if (collectionConstructor is not null)
            {
                // Read-only collection types wrap a populated list instead of exposing Add.
                var listType = typeof(List<>).MakeGenericType(outputElementType);
                var listConversion = (LambdaExpression)typeof(DuckDBArrayConverter<TModelCollection, TConcreteModelCollection, TProviderCollection>)
                    .GetMethod(nameof(ArrayConversionExpression), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(typeof(TInput), listType, listType)
                    .Invoke(null, [elementConversionExpression])!;
                return Lambda<Func<TInput, TOutput>>(
                    Condition(
                        Equal(input, Constant(null, typeof(TInput))),
                        Default(typeof(TOutput)),
                        Convert(New(collectionConstructor, Invoke(listConversion, input)), typeof(TOutput))),
                    input);
            }

            return Lambda<Func<TInput, TOutput>>(
                Throw(
                    New(
                        typeof(InvalidOperationException).GetConstructor([typeof(string)])!,
                        Constant($"Type {typeof(TConcreteOutput)} cannot be instantiated as it does not have a public parameterless constructor.")),
                    typeof(TOutput)),
                input);
        }

        expressions.AddRange(
        [
            Assign(lengthVariable, getInputLength),

            Assign(output, instantiateOutput)
        ]);

        if (indexer is not null)
        {
            var counter = Parameter(typeof(int), "i");

            expressions.Add(
                ForLoop(
                    loopVar: counter,
                    initValue: Constant(0),
                    condition: LessThan(counter, lengthVariable),
                    increment: AddAssign(counter, Constant(1)),
                    loopContent:
                    typeof(TConcreteOutput).IsArray
                        ? Assign(
                            ArrayAccess(output, counter),
                            elementConversionExpression is null
                                ? indexer(counter)
                                : Invoke(elementConversionExpression, indexer(counter)))
                        : Call(
                            output,
                            typeof(TConcreteOutput).GetMethod("Add", [outputElementType])!,
                            elementConversionExpression is null
                                ? indexer(counter)
                                : Invoke(elementConversionExpression, indexer(counter)))));
        }
        else
        {
            var enumerableType = typeof(IEnumerable<>).MakeGenericType(inputElementType);
            var enumeratorType = typeof(IEnumerator<>).MakeGenericType(inputElementType);

            var enumeratorVariable = Variable(enumeratorType, "enumerator");
            var counterVariable = Variable(typeof(int), "variable");
            variables.AddRange([enumeratorVariable, counterVariable]);

            expressions.AddRange(
            [
                // enumerator = input.GetEnumerator();
                Assign(enumeratorVariable, Call(input, enumerableType.GetMethod(nameof(IEnumerable<object>.GetEnumerator))!)),

                // counter = 0;
                Assign(counterVariable, Constant(0))
            ]);

            var breakLabel = Label("LoopBreak");

            var loop =
                Loop(
                    IfThenElse(
                        Equal(Call(enumeratorVariable, typeof(IEnumerator).GetMethod(nameof(IEnumerator.MoveNext))!), Constant(true)),
                        Block(
                            typeof(TConcreteOutput).IsArray
                                // output[counter] = enumerator.Current;
                                ? Assign(
                                    ArrayAccess(output, counterVariable),
                                    elementConversionExpression is null
                                        ? Property(enumeratorVariable, "Current")
                                        : Invoke(elementConversionExpression, Property(enumeratorVariable, "Current")))
                                // output.Add(enumerator.Current);
                                : Call(
                                    output,
                                    typeof(TConcreteOutput).GetMethod("Add", [outputElementType])!,
                                    elementConversionExpression is null
                                        ? Property(enumeratorVariable, "Current")
                                        : Invoke(elementConversionExpression, Property(enumeratorVariable, "Current"))),

                            // counter++;
                            AddAssign(counterVariable, Constant(1))),
                        Break(breakLabel)),
                    breakLabel);

            expressions.Add(
                TryFinally(
                    loop,
                    Call(enumeratorVariable, typeof(IDisposable).GetMethod(nameof(IDisposable.Dispose))!)));
        }

        // return output;
        expressions.Add(output);

        Expression body = Block(typeof(TOutput), variables, expressions);

        if (!typeof(TInput).IsValueType)
        {
            body = Condition(
                ReferenceEqual(input, Constant(null, typeof(TInput))),
                typeof(TOutput).IsValueType
                    ? New(typeof(TConcreteOutput))
                    : Constant(null, typeof(TOutput)),
                body);
        }

        return Lambda<Func<TInput, TOutput>>(body, input);
    }

    private static Expression ForLoop(
        ParameterExpression loopVar,
        Expression initValue,
        Expression condition,
        Expression increment,
        Expression loopContent)
    {
        var initAssign = Assign(loopVar, initValue);
        var breakLabel = Label("LoopBreak");
        var loop = Block(
            [loopVar],
            initAssign,
            Loop(
                IfThenElse(
                    condition,
                    Block(
                        loopContent,
                        increment
                    ),
                    Break(breakLabel)
                ),
                breakLabel)
        );

        return loop;
    }
}