using System.Text.Json.Serialization;

namespace ProteusAutoEngine.Model;

public sealed record CircuitSpec(
    [property: JsonPropertyName("projectName")] string ProjectName,
    [property: JsonPropertyName("templatePdsprj")] string? TemplatePdsprj,
    [property: JsonPropertyName("components")] List<ComponentSpec> Components,
    [property: JsonPropertyName("nets")] List<NetSpec> Nets
);

public sealed record ComponentSpec(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("libraryPart")] string LibraryPart,
    [property: JsonPropertyName("libFile")] string? LibFile,
    [property: JsonPropertyName("value")] string? Value,
    [property: JsonPropertyName("xThou")] int? XThou,
    [property: JsonPropertyName("yThou")] int? YThou,
    [property: JsonPropertyName("properties")] Dictionary<string, string>? Properties
);

public sealed record NetSpec(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("pins")] List<PinRef> Pins,
    [property: JsonPropertyName("useLabels")] bool? UseLabels = null
);

public sealed record PinRef(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("pin")] string Pin
);

public enum PinDirection
{
    Input,
    Output,
    Power,
    Other
}

public sealed record LibPin(
    int Index,
    string Name,
    string Number,
    int AttachXThou,
    int AttachYThou,
    int TipXThou,
    int TipYThou,
    string SymbolName,
    uint Flags,
    int StubLengthThou,
    PinDirection Direction
);

public sealed record PinEndpoint(
    string Ref,
    int PinIndex,
    string PinName,
    string PinNumber,
    int XThou,
    int YThou,
    PinDirection Direction
);

public sealed record PlacedComponent(
    ComponentSpec Spec,
    int Uid,
    int XThou,
    int YThou,
    string Package,
    string PropertiesString,
    bool IsPrimitiveStyle,
    byte RecordTag,
    byte TypeFlag,
    List<PinEndpoint> Pins
);

public sealed record JunctionNode(
    int Id,
    string NetName,
    int XThou,
    int YThou,
    List<string> WireIds
);

public readonly record struct GridPoint(
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y
);

public sealed record WireSegment(
    string Id,
    string NetName,
    List<GridPoint> Points,
    string EndpointA,
    string EndpointB
);

public sealed record TerminalStub(
    int Id,
    int Uid,
    string NetName,
    string CompKey,
    int XThou,
    int YThou,
    uint Flags,
    int LabelXThou,
    int LabelYThou,
    ushort Justify,
    string WireId
);

public sealed record CompiledLayout(
    string ProjectName,
    string OutputPdsprj,
    List<PlacedComponent> Components,
    List<JunctionNode> Junctions,
    List<WireSegment> Wires,
    List<TerminalStub> Terminals
);
