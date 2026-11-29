using System.Text.Json.Nodes;
using CommunityToolkit.Aspire.Typesense.Client;
using Typesense;

namespace CommunityToolkit.Aspire.Typesense.Simulation;

/// <summary>
/// Extensions that connect the in-memory Typesense simulation to the Aspire client integration.
/// </summary>
public static class SimulationExtensions
{
    /// <summary>
    /// Enables zero-infrastructure simulation: the DI container resolves
    /// <see cref="ITypesenseClient"/> to a full in-memory engine instead of a real Typesense server.
    /// Perfect for unit tests, local development and CI.
    /// </summary>
    public static void UseSimulation(
        this TypesenseClientOptions options,
        Action<InMemoryTypesenseClient>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Simulation = true;
        options.SimulationFactory = () =>
        {
            var simulator = new InMemoryTypesenseClient();
            configure?.Invoke(simulator);
            return simulator;
        };
    }

    /// <summary>Registers a specific simulated instance (shareable across tests).</summary>
    public static void UseSimulation(
        this TypesenseClientOptions options,
        InMemoryTypesenseClient instance)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(instance);
        options.Simulation = true;
        options.SimulationInstance = instance;
    }

    /// <summary>Seeds a shared simulated instance directly.</summary>
    public static InMemoryTypesenseClient WithCollection<T>(this InMemoryTypesenseClient simulator, string name, IEnumerable<T> documents)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(simulator);

        if (!simulator.CollectionExists(name))
        {
            simulator.CreateCollection(new Schema(
                name,
                InferFields(documents.FirstOrDefault()),
                DefaultSortingFieldFor(documents.FirstOrDefault())));
        }

        simulator.ImportDocuments(name, documents);
        return simulator;
    }

    /// <summary>Seeds a shared simulated instance with an explicit schema.</summary>
    public static InMemoryTypesenseClient WithCollection<T>(this InMemoryTypesenseClient simulator, Schema schema, IEnumerable<T> documents)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(simulator);
        simulator.CreateCollection(schema);
        simulator.ImportDocuments(schema.Name, documents);
        return simulator;
    }

    private static IEnumerable<Field> InferFields<T>(T? sample) where T : class
    {
        if (sample is null)
        {
            return [new Field("id", FieldType.String)];
        }

        var fields = new List<Field> { new("id", FieldType.String) };
        foreach (var property in typeof(T).GetProperties())
        {
            if (property.Name == "Id")
            {
                continue;
            }

            var type = property.PropertyType;
            fields.Add(new Field(property.Name, ToFieldType(type), facet: false, optional: true));
        }

        return fields;
    }

    private static FieldType ToFieldType(Type type)
    {
        if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            || type.GetGenericTypeDefinition() == typeof(List<>)
            || type.GetGenericTypeDefinition() == typeof(IList<>)
            || type.GetGenericTypeDefinition() == typeof(ICollection<>)))
        {
            var inner = ToFieldType(type.GetGenericArguments()[0]);
            return inner switch
            {
                FieldType.String => FieldType.StringArray,
                FieldType.Int32 => FieldType.Int32Array,
                FieldType.Int64 => FieldType.Int64Array,
                FieldType.Float => FieldType.FloatArray,
                FieldType.Bool => FieldType.BoolArray,
                _ => FieldType.StringArray,
            };
        }

        var nullable = Nullable.GetUnderlyingType(type);
        if (nullable is not null)
        {
            type = nullable;
        }

        if (type == typeof(int) || type == typeof(short) || type == typeof(byte)) return FieldType.Int32;
        if (type == typeof(long)) return FieldType.Int64;
        if (type == typeof(double) || type == typeof(decimal) || type == typeof(float)) return FieldType.Float;
        if (type == typeof(bool)) return FieldType.Bool;
        return FieldType.String;
    }

    private static string? DefaultSortingFieldFor<T>(T? sample) where T : class
    {
        if (sample is null)
        {
            return null;
        }

        var numeric = typeof(T).GetProperties()
            .FirstOrDefault(p => p.Name != "Id" && (p.PropertyType == typeof(int) || p.PropertyType == typeof(long) || p.PropertyType == typeof(double)));
        return numeric?.Name;
    }
}
