// role: reusable module/helper
// Shared MCP SDK edge for F# producers: explicit-schema tools, strict typed arguments, structured results, stdio hosting.
module McpAdapter

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open ModelContextProtocol.Protocol
open ModelContextProtocol.Server

let private bindingOptions =
    JsonSerializerOptions(
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    )

let private invalid (name: string) = Error $"argument '{name}' is unknown or has an invalid value"

// Absent fields bind to None; explicit nulls, unknown properties and wrong types fail without exposing .NET type names.
let private bind<'Args> (request: RequestContext<CallToolRequestParams>) : Result<'Args, string> =
    let arguments = request.Params.Arguments |> Option.ofObj |> Option.defaultWith (fun () -> dict [])

    // Schemas allow no null values, and binding alone would read null as absent.
    match arguments |> Seq.tryFind (fun argument -> argument.Value.ValueKind = JsonValueKind.Null) with
    | Some argument -> invalid argument.Key
    | None ->
        try
            Ok(JsonSerializer.SerializeToElement(arguments).Deserialize<'Args> bindingOptions)
        with :? JsonException as error ->
            match error.Path with
            | path when not (isNull path) && path.StartsWith "$." -> invalid (path.Substring 2)
            | _ -> Error "arguments are invalid"

let result (isError: bool) (payload: JsonNode) : CallToolResult =
    CallToolResult(
        Content = [| TextContentBlock(Text = payload.ToJsonString()) :> ContentBlock |],
        StructuredContent = Nullable(JsonSerializer.SerializeToElement payload),
        IsError = Nullable isError
    )

let requestTool
    (name: string)
    (description: string)
    (inputSchema: string)
    (handler: RequestContext<CallToolRequestParams> -> CancellationToken -> Task<CallToolResult>)
    : McpServerTool =
    let protocol = Tool(Name = name, Description = description, InputSchema = JsonElement.Parse inputSchema)

    { new McpServerTool() with
        member _.ProtocolTool = protocol
        member _.Metadata = [||]
        member _.InvokeAsync(request, cancellationToken) = ValueTask<CallToolResult>(handler request cancellationToken) }

let tool<'Args>
    (name: string)
    (description: string)
    (inputSchema: string)
    (handler: Result<'Args, string> -> CancellationToken -> Task<CallToolResult>)
    : McpServerTool =
    requestTool name description inputSchema (fun request cancellationToken ->
        handler (bind request) cancellationToken)

let runStdio (name: string) (version: string) (protocolVersion: string option) (tools: McpServerTool list) : Task =
    task {
        let options =
            McpServerOptions(
                ServerInfo = Implementation(Name = name, Version = version),
                ToolCollection = McpServerPrimitiveCollection<McpServerTool>()
            )

        protocolVersion |> Option.iter (fun value -> options.ProtocolVersion <- value)
        tools |> List.iter options.ToolCollection.Add
        let transport = new StdioServerTransport(options)
        // The SDK lets in-flight calls finish after stdin closes; cancel them so child processes stop with the session.
        let stop = new CancellationTokenSource()
        transport.MessageReader.Completion.ContinueWith(fun (_: Task) -> stop.Cancel()) |> ignore
        do! McpServer.Create(transport, options).RunAsync stop.Token
    }
