namespace Faqt.Formatting

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.RegularExpressions
open System.Threading
open YamlDotNet.Core
open YamlDotNet.Core.Events
open YamlDotNet.RepresentationModel
open Faqt
open Faqt.Configuration


/// Wrap values in TryFormat to catch serialization exceptions and use a safe fallback serialization format for the
/// wrapped value. Not needed for top-level values added in With(...). Useful e.g. when wrapping values in records or
/// when serializing individual items in a sequence.
[<Struct>]
type TryFormat =
    /// Wrap values in TryFormat to catch serialization exceptions and use a safe fallback serialization format for the
    /// wrapped value. Not needed for top-level values added in With(...). Useful e.g. when wrapping values in records
    /// or when serializing individual items in a sequence.
    | TryFormat of (obj | null)


/// Contains the data used to render an assertion failure.
type FailureData = {

    /// The subject names. Contains the original subject name and any transformations.
    Subject: string list

    /// A user-supplied message.
    Because: string option

    /// The name of the failed assertion method.
    Should: string

    /// Any additional key-value pairs to add to the assertion failure message.
    Extra: (string * obj) list
}


module internal HttpHeader =


    let private urlHeaders =
        HashSet([ "Location"; "Content-Location"; "Referer" ], StringComparer.OrdinalIgnoreCase)


    /// Applies MapHttpUrls (for URL headers) and then MapHttpHeaderValues.
    let mapValue (config: FaqtConfig) (name: string) (value: string) =
        // The raw value and exception messages may contain secrets; only include the exception type.
        let urlMapped =
            // C# callers and F# callers without nullness checking can pass a null expected value to header assertions.
            if urlHeaders.Contains name && not (isNull (box value)) then
                try
                    Ok(config.MapHttpUrls value)
                with ex ->
                    Error $"[header value omitted: URL mapping failed with %s{ex.GetType().FullName}]"
            else
                Ok value

        match urlMapped with
        | Error placeholder -> placeholder
        | Ok value ->
            try
                config.MapHttpHeaderValues name value
            with ex ->
                $"[header value omitted: header mapping failed with %s{ex.GetType().FullName}]"


module internal HttpContent =


    let private readPreview (c: HttpContent) maxLength (buffer: MemoryStream) =
        // Obtaining a stream can itself buffer generated content, such as JsonContent.
        let stream = c.ReadAsStream()
        let canSeek = stream.CanSeek
        let position = if canSeek then stream.Position else 0L

        try
            // ByteArrayContent owns the complete body; other content exposes the remaining stream.
            if canSeek && c :? ByteArrayContent then
                stream.Position <- 0L

            let bytes = Array.zeroCreate<byte> (min maxLength 4096)
            let mutable finished = false

            while buffer.Length < int64 maxLength && not finished do
                let count = stream.Read(bytes, 0, min bytes.Length (maxLength - int buffer.Length))

                if count = 0 then
                    finished <- true
                else
                    buffer.Write(bytes, 0, count)

            let truncated = not finished && stream.ReadByte() <> -1

            let note =
                if canSeek then
                    ""
                else
                    "\n[nonseekable stream consumed for preview; subsequent reads resume after the consumed bytes]"

            truncated, note
        finally
            if canSeek then
                stream.Position <- position


    let private tryFormatJson (str: string) =
        try
            let serializerOptions =
                JsonSerializerOptions(WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

            let formatter =
                FracturedJson.Formatter(Options = FracturedJson.FracturedJsonOptions(OmitTrailingWhitespace = true))

            let doc = JsonDocument.Parse(str)
            formatter.Serialize(doc, 0, serializerOptions).Trim() |> Some
        with _ ->
            None


    let private tryFormat str =
        [ tryFormatJson ]
        |> List.tryPick (fun f -> f str)
        |> Option.map (sprintf "[content has been formatted]\n%s")
        |> Option.defaultValue str


    let private tryGetEncoding (c: HttpContent) =
        c.Headers.ContentType
        |> Option.ofObj
        |> Option.bind (fun ct -> ct.CharSet |> Option.ofObj)
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.bind (fun charset ->
            try
                Encoding.GetEncoding(charset.Trim('"')) |> Some
            with _ ->
                None
        )


    let private previewOmissionReason shouldPreview =
        try
            if shouldPreview () then
                None
            else
                Some "[content omitted by configuration]"
        with ex ->
            // The predicate's exception message may contain secrets.
            Some $"[content omitted: preview predicate failed with %s{ex.GetType().FullName}]"


    let serializeAppend (config: FaqtConfig) shouldPreview (sb: StringBuilder) (c: HttpContent) =
        let maxLength = config.HttpContentMaxLength

        let appendHeaders includeComputedLength =
            let hasContentLengthHeader =
                c.Headers |> Seq.exists (fun h -> h.Key = "Content-Length")

            for h in c.Headers do
                for v in h.Value do
                    sb.AppendLine().Append(h.Key).Append(": ").Append(HttpHeader.mapValue config h.Key v)
                    |> ignore

            if includeComputedLength && not hasContentLengthHeader then
                match c.Headers.ContentLength with
                | contentLength when contentLength.HasValue ->
                    sb.AppendLine().Append("Content-Length: ").Append(contentLength.Value: int64)
                    |> ignore
                | _ -> ()

        let hasEmptyBody () =
            let length = c.Headers.ContentLength
            length.HasValue && length.Value = 0L

        try
            let omissionReason =
                if maxLength = 0 then
                    Some "[content omitted: preview limit is 0]"
                else
                    previewOmissionReason shouldPreview

            match omissionReason with
            | Some reason ->
                // Computing Content-Length can run custom content code even when the body is omitted.
                appendHeaders false
                sb.AppendLine().AppendLine().Append(reason) |> ignore
            | None when hasEmptyBody () ->
                if c.Headers |> Seq.exists (fun h -> h.Key <> "Content-Length") then
                    appendHeaders true
            | None ->
                let strContent, note =
                    use buffer = new MemoryStream()
                    let truncated, note = readPreview c maxLength buffer
                    buffer.Position <- 0L

                    use reader =
                        new StreamReader(
                            buffer,
                            tryGetEncoding c |> Option.defaultValue Encoding.UTF8,
                            detectEncodingFromByteOrderMarks = true,
                            leaveOpen = true
                        )

                    let strContent =
                        reader.ReadToEnd()
                        |> if config.FormatHttpContent && not truncated then
                               tryFormat
                           else
                               id
                        |> String.truncate $"…\n[content truncated after %i{maxLength} characters]" maxLength

                    let strContent =
                        if truncated then
                            strContent + $"…\n[content truncated after %i{maxLength} bytes]"
                        else
                            strContent

                    strContent, note

                appendHeaders true
                sb.AppendLine().AppendLine().Append(strContent).Append(note) |> ignore
        with
        | :? ObjectDisposedException ->
            sb.AppendLine().AppendLine().Append("[content is disposed and cannot be read]")
            |> ignore
        | ex ->
            sb
                .AppendLine()
                .AppendLine()
                .AppendLine("An exception occured trying to get the content:")
                .Append(ex.ToString())
            |> ignore


module internal HttpRequestMessage =


    let serialize (config: FaqtConfig) (m: HttpRequestMessage) =
        let sb = StringBuilder()

        sb
            .Append(m.Method.ToString())
            .Append(" ")
            .Append(
                match m.RequestUri with
                | null -> "[HttpRequestMessage.RequestUri not initialized]"
                | uri ->
                    try
                        config.MapHttpUrls(string uri)
                    with ex ->
                        // The raw URL and exception message may contain secrets; only include the exception type.
                        $"[request URL omitted: URL mapping failed with %s{ex.GetType().FullName}]"
            )
            .Append(" HTTP/")
            .Append(m.Version.ToString())
        |> ignore

        for h in m.Headers do
            for v in h.Value do
                sb.AppendLine().Append(h.Key).Append(": ").Append(HttpHeader.mapValue config h.Key v)
                |> ignore

        m.Content
        |> Option.ofObj
        |> Option.iter (HttpContent.serializeAppend config (fun () -> config.ShouldPreviewHttpRequestContent m) sb)

        sb.ToString()


module internal HttpResponseMessage =


    let serialize (config: FaqtConfig) (m: HttpResponseMessage) =
        let sb = StringBuilder()

        sb
            .Append("HTTP/")
            .Append(m.Version.ToString())
            .Append(" ")
            .Append(int m.StatusCode)
            .Append(" ")
            .Append(m.ReasonPhrase)
        |> ignore

        for h in m.Headers do
            for v in h.Value do
                sb.AppendLine().Append(h.Key).Append(": ").Append(HttpHeader.mapValue config h.Key v)
                |> ignore

        m.Content
        |> Option.ofObj
        |> Option.iter (HttpContent.serializeAppend config (fun () -> config.ShouldPreviewHttpResponseContent m) sb)

        sb.ToString()


type private MappedValueConverter<'a, 'b>(mapping: 'a -> 'b, includeSubtypes) =
    inherit JsonConverter<'a>()

    let activeWrites = new ThreadLocal<(Utf8JsonWriter * int) list>(fun () -> [])

    override this.CanConvert(t: Type) =
        if includeSubtypes then
            typeof<'a>.IsAssignableFrom(t)
        else
            base.CanConvert(t)

    override this.Read(_, _, _) =
        raise <| NotSupportedException("Can only write")

    override this.Write(writer, value, options) =
        let previous = activeWrites.Value
        let depth = writer.CurrentDepth

        // Detect actual re-entry without blocking custom object converters or projections of child values.
        if
            previous
            |> List.exists (fun (activeWriter, activeDepth) ->
                Object.ReferenceEquals(activeWriter, writer) && activeDepth = depth
            )
        then
            raise
            <| JsonException("The projected value would select the same formatter converter recursively.")

        activeWrites.Value <- (writer, depth) :: previous

        try
            JsonSerializer.Serialize(writer, mapping value, options)
        finally
            activeWrites.Value <- previous


type private FailureDataConverter() =
    inherit JsonConverter<FailureData>()

    override this.Read(_, _, _) =
        raise <| NotSupportedException("Can only write")

    override this.Write(writer, value, options) =
        writer.WriteStartObject()
        writer.WritePropertyName("Subject")

        if value.Subject.Length > 1 then
            writer.WriteStartArray()

        for x in value.Subject do
            writer.WriteStringValue(x)

        if value.Subject.Length > 1 then
            writer.WriteEndArray()

        match value.Because with
        | None
        | Some "" -> ()
        | Some bc ->
            writer.WritePropertyName("Because")
            writer.WriteStringValue(bc)

        writer.WritePropertyName("Should")
        writer.WriteStringValue(value.Should)

        for k, v in value.Extra do
            writer.WritePropertyName(k)
            JsonSerializer.Serialize(writer, TryFormat v, options)

        writer.WriteEndObject()


type private TryFormatConverter(fallback: exn -> obj -> obj) =
    inherit JsonConverter<TryFormat>()

    // Each wrapper starts a fresh serializer, so its cycle/depth tracking must span those calls.
    let activeValues = new ThreadLocal<(obj | null) list>(fun () -> [])

    let getMaxDepth (options: JsonSerializerOptions) =
        if options.MaxDepth = 0 then 64 else options.MaxDepth

    let withSerializationScope value options action =
        let previous = activeValues.Value
        let maxDepth = getMaxDepth options

        if
            previous.Length >= maxDepth
            || previous |> List.exists (fun active -> Object.ReferenceEquals(active, value))
        then
            raise
            <| JsonException("A cycle or excessive nesting was detected while serializing a TryFormat value.")

        activeValues.Value <- value :: previous

        try
            action ()
        finally
            activeValues.Value <- previous

    let serialize (value: obj | null) (options: JsonSerializerOptions) =
        let t = if isNull value then typeof<obj> else value.GetType()
        JsonSerializer.Serialize(value, t, options)

    let parse maxDepth (json: string) =
        JsonDocument.Parse(json, JsonDocumentOptions(MaxDepth = maxDepth))

    let serializePropertyName (value: obj | null) (options: JsonSerializerOptions) =
        let str = serialize value options
        use doc = parse (getMaxDepth options) str

        if doc.RootElement.ValueKind = JsonValueKind.String then
            doc.RootElement.GetString()
        else
            str

    override this.Read(_, _, _) =
        raise <| NotSupportedException("Can only write")

    override this.Write(writer, TryFormat value, options) =
        // Enter outside the catch so a recursive fallback cannot catch and retry its own cycle error.
        withSerializationScope
            value
            options
            (fun () ->
                try
                    // Serialize to a string first to ensure failures do not leave the caller's writer in a partial state.
                    // For the same reason, only accept the depth that remains in the caller's writer.
                    use doc =
                        serialize value options |> parse (getMaxDepth options - writer.CurrentDepth)

                    doc.WriteTo(writer)
                with ex ->
                    let fallbackValue = fallback ex value

                    let fallbackType =
                        if isNull fallbackValue then
                            typeof<obj>
                        else
                            fallbackValue.GetType()

                    JsonSerializer.Serialize(writer, fallbackValue, fallbackType, options)
            )

    override this.WriteAsPropertyName(writer, TryFormat value, options) =
        withSerializationScope
            value
            options
            (fun () ->
                try
                    writer.WritePropertyName(serializePropertyName value options)
                with ex ->
                    writer.WritePropertyName(serializePropertyName (fallback ex value) options)
            )


type private NoOpYamlVisitor() =
    inherit YamlVisitorBase()


type private JsonToYamlConverterVisitor(doc: YamlDocument) =
    inherit YamlVisitorBase()

    let isNumeric (x: string) =
        // https://stackoverflow.com/a/6425559/2978652
        Regex.IsMatch(x, @"^-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?$", RegexOptions.Compiled)

    override _.Visit(scalar: YamlScalarNode) =
        // Since we transform from JSON, DoubleQuoted are JSON strings (and keys), as opposed to numbers/null
        if scalar.Style = ScalarStyle.DoubleQuoted then
            if scalar.Value.Contains("\n") then
                scalar.Style <- ScalarStyle.Literal
            elif
                scalar.Value = "null"
                || scalar.Value = "true"
                || scalar.Value = "false"
                || isNumeric scalar.Value
            then
                scalar.Style <- ScalarStyle.SingleQuoted
            else
                scalar.Style <- ScalarStyle.Plain

        base.Visit(scalar)

    override _.Visit(sequence: YamlSequenceNode) =
        let hasOnlyScalarChildren =
            sequence.Children |> Seq.forall (fun x -> x.NodeType = YamlNodeType.Scalar)

        let isValueOfTopLevelSubjectNode =
            match doc.RootNode with
            | :? YamlMappingNode as n ->
                n
                |> Seq.exists (fun kvp -> kvp.Key.ToString() = "Subject" && kvp.Value = sequence)
            | _ -> false

        if hasOnlyScalarChildren && not isValueOfTopLevelSubjectNode then
            sequence.Style <- SequenceStyle.Flow
        else
            sequence.Style <- SequenceStyle.Block

        base.Visit(sequence)

    override _.Visit(mapping: YamlMappingNode) =
        mapping.Style <- MappingStyle.Block
        base.Visit(mapping)


[<AutoOpen>]
module private FormattingHelpers =


    let safeToString (value: obj | null) =
        if isNull value then
            null
        else
            try
                value.ToString()
            with ex ->
                $"[ToString() threw: %s{ex.Message}]"


    let formatAsYaml getYamlVisitor (json: string) =
        // JsonSerializerOptions.MaxDepth already limits the nesting, and users can set it above YamlStream's default limit.
        let yaml = YamlStream(MaxDepth = 0)

        let loaded =
            try
                yaml.Load(new StringReader(json))
                true
            with :? YamlException ->
                // JSON can contain duplicate property names that YAML mappings cannot represent.
                false

        if loaded then
            yaml.Accept(getYamlVisitor yaml.Documents[0])
            let outputYaml = new StringWriter()
            yaml.Save(outputYaml, false)
            outputYaml.Flush()
            outputYaml.ToString().Trim().Trim('.', '-').Trim()
        else
            // Preserve every property and let the assertion report its original failure.
            json


    let getFormatter configureOptions formatAsYaml =
        let options = JsonSerializerOptions()
        configureOptions options
        fun data -> JsonSerializer.Serialize(data, options) |> formatAsYaml


/// A type to help configure the default YAML-based assertion message format.
type YamlFormatterBuilder = private {
    configureJsonSerializerOptions: YamlFormatterBuilder -> JsonSerializerOptions -> unit
    getJsonFSharpOptions: unit -> JsonFSharpOptions
    tryFormatFallback: exn -> obj -> obj
    getYamlVisitor: YamlDocument -> YamlVisitorBase
} with


    member private this.ConfigureJsonSerializerOptions'
        (configure: YamlFormatterBuilder -> JsonSerializerOptions -> unit)
        =
        {
            this with
                configureJsonSerializerOptions =
                    fun builder opts ->
                        this.configureJsonSerializerOptions builder opts
                        configure builder opts
        }


    /// Adds a function to configure JsonSerializerOptions. Multiple calls are allowed and will be run in order.
    member this.ConfigureJsonSerializerOptions(configure: JsonSerializerOptions -> unit) =
        if isNull (box configure) then
            nullArg (nameof configure)

        this.ConfigureJsonSerializerOptions'(fun _ -> configure)


    /// Adds a function to configure JsonFSharpOptions. Multiple calls are allowed and will be run in order.
    member this.ConfigureJsonFSharpOptions(configure: JsonFSharpOptions -> JsonFSharpOptions) =
        if isNull (box configure) then
            nullArg (nameof configure)

        {
            this with
                getJsonFSharpOptions = this.getJsonFSharpOptions >> configure
        }


    member private this.AddConverter'(getConverter: YamlFormatterBuilder -> #JsonConverter) =
        this.ConfigureJsonSerializerOptions'(fun builder c -> c.Converters.Insert(0, getConverter builder))


    /// Adds the specified JSON converter. If multiple converters return true for CanConvert, the last one added takes
    /// precedence.
    member this.AddConverter(converter: #JsonConverter) =
        if isNull (box converter) then
            nullArg (nameof converter)

        this.AddConverter'(fun _ -> converter)


    /// Adds a converter that serializes a transformed value instead of the original value. Only the last added
    /// converter for any given input type will take effect. Subtypes of the input type are included.
    /// The projected type must not be assignable to the input type, since that would select this converter again.
    member this.SerializeAs(projection: 'a -> 'b) =
        if isNull (box projection) then
            nullArg (nameof projection)

        if typeof<'a>.IsAssignableFrom(typeof<'b>) then
            invalidArg
                (nameof projection)
                "The projected type must not be assignable to the input type, or a stack overflow would occur"

        this.AddConverter(MappedValueConverter(projection, true))


    /// Adds a converter that serializes a transformed value instead of the original value. Only the last added
    /// converter for any given input type will take effect. Subtypes of the input type are not included.
    member this.SerializeExactAs(projection: 'a -> 'b) =
        if isNull (box projection) then
            nullArg (nameof projection)

        if typeof<'a> = typeof<'b> then
            invalidArg
                (nameof projection)
                "The projected type must be different from the input type, or a stack overflow would occur"

        this.AddConverter(MappedValueConverter(projection, false))


    /// Sets the transformation (e.g. ToString) that is used when values wrapped in TryFormat fail serialization.
    /// Only the last call to this method will take effect.
    member this.TryFormatFallback(projection: exn -> obj -> obj) =
        if isNull (box projection) then
            nullArg (nameof projection)

        {
            this with
                tryFormatFallback = projection
        }


    /// Specifies which YAML visitor is used when converting JSON to YAML. Only the last call to this method will take
    /// effect. The visitor is not invoked when JSON cannot be loaded as YAML.
    member this.SetYamlVisitor(getYamlVisitor: YamlDocument -> YamlVisitorBase) =
        if isNull (box getYamlVisitor) then
            nullArg (nameof getYamlVisitor)

        {
            this with
                getYamlVisitor = getYamlVisitor
        }


    /// Returns a formatter according to the current configuration. Falls back to the serialized JSON if it cannot
    /// be loaded as YAML, for example when it contains duplicate property names.
    member this.Build() =
        let configure = this.configureJsonSerializerOptions this
        getFormatter configure (formatAsYaml this.getYamlVisitor)


    /// Returns a minimal builder. Note that changes to this format is not considered a breaking change. The builder is
    /// immutable; all instance methods return a new instance.
    static member Empty = {
        configureJsonSerializerOptions = fun _ _ -> ()
        getJsonFSharpOptions = fun _ -> JsonFSharpOptions.Default()
        tryFormatFallback =
            fun ex obj -> {|
                ``SERIALIZATION EXCEPTION`` = ex
                ToString = safeToString obj
            |}
        getYamlVisitor = fun _ -> NoOpYamlVisitor()
    }


    /// Returns the default builder. Note that changes to this format is not considered a breaking change. The builder
    /// is immutable; all instance methods return a new instance.
    static member Default =
        YamlFormatterBuilder.Empty
            .ConfigureJsonSerializerOptions(fun opts ->
                opts.NumberHandling <- opts.NumberHandling ||| JsonNumberHandling.AllowNamedFloatingPointLiterals
            )
            .ConfigureJsonFSharpOptions(fun opts ->
                opts
                    .WithUnionExternalTag()
                    .WithUnionNamedFields()
                    .WithUnionFieldNamesFromTypes()
                    .WithUnionUnwrapFieldlessTags()
                    .WithUnionUnwrapSingleFieldCases()
                    .WithUnwrapOption(false)
#if NET8_0_OR_GREATER
                    .WithMapFormat(MapFormat.Object)
#endif
            )
            .AddConverter'(fun builder -> builder.getJsonFSharpOptions () |> JsonFSharpConverter)
            .AddConverter'(fun builder -> TryFormatConverter(builder.tryFormatFallback))
            .AddConverter(FailureDataConverter())
            .AddConverter(JsonStringEnumConverter())
            .SerializeAs(string<Exception>)
            .SerializeAs(fun (t: Type) -> t.AssertionName)
            .SerializeAs(fun (ci: CultureInfo) -> if ci.Name = "" then "invariant" else ci.Name)
            .SerializeAs(fun x -> HttpRequestMessage.serialize Config.Current x)
            .SerializeAs(fun x -> HttpResponseMessage.serialize Config.Current x)
            .SerializeAs(fun (c: HttpStatusCode) ->
                let reasonPhrase =
                    match (new HttpResponseMessage(c)).ReasonPhrase with
                    | null
                    | "" -> string c
                    | s -> s

                if reasonPhrase = string (int c) then
                    string (int c)
                else
                    $"%i{int c} %s{reasonPhrase}"
            )
            .SerializeAs(fun (xs: seq<byte>) -> Convert.ToHexString(Seq.toArray xs))
            .SerializeAs(fun (xs: byte[]) -> Convert.ToHexString(xs))
            .SetYamlVisitor(fun doc -> JsonToYamlConverterVisitor(doc))


/// Allows changing the current formatter, either temporarily (for the current thread) or globally.
type Formatter private () =


    static let mutable globalFormatter: FailureData -> string =
        YamlFormatterBuilder.Default.Build()


    static let localFormatter: AsyncLocal<(FailureData -> string) | null> = AsyncLocal()


    static member internal Current =
        match localFormatter.Value with
        | null -> globalFormatter
        | formatter -> formatter


    /// Sets the specified formatter as the default global formatter.
    static member Set(format) =
        if isNull (box format) then
            nullArg (nameof format)

        globalFormatter <- format


    /// Sets the specified formatter as the formatter for the current thread. When the returned value is disposed, the
    /// old formatter is restored.
    static member With(format) =
        if isNull (box format) then
            nullArg (nameof format)

        let oldLocalFormatter = localFormatter.Value
        localFormatter.Value <- format

        { new IDisposable with
            member _.Dispose() =
                localFormatter.Value <- oldLocalFormatter
        }
