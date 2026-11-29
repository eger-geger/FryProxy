module FryProxy.Http2.Request

open System
open System.Net.Http
open FryProxy.Http

[<Struct>]
type HeaderFields = { Method: HttpMethod; Scheme: string; Authority: string; Path: string }


module private HeaderFields =

    [<Struct>]
    type State =
        { Method: HttpMethod ValueOption
          Scheme: string ValueOption
          Authority: string ValueOption
          Path: string ValueOption }

    let emptyState =
        { Method = ValueNone
          Scheme = ValueNone
          Authority = ValueNone
          Path = ValueNone }

    let inline isValidPathAndQuery (path: string) =
        path[0] = '/' && Uri.IsWellFormedUriString(path, UriKind.Relative)

    let inline isHttpScheme scheme =
        String.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase)
        || String.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase)

    let inline validatePath (method: HttpMethod) (scheme: string) (path: string voption) : Result<string, string> =
        match path with
        | ValueNone when method = HttpMethod.Connect -> Ok ""
        | ValueNone -> Error ":path is required"
        | ValueSome _ when method = HttpMethod.Connect -> Error "CONNECT requests must omit :scheme and :path"
        | ValueSome "" when not (isHttpScheme scheme) -> Ok ""
        | ValueSome "*" when method = HttpMethod.Options -> Ok "*"
        | ValueSome "*" -> Error ":path value '*' is allowed for OPTIONS method only"
        | ValueSome "" when method = HttpMethod.Options -> Ok ""
        | ValueSome("" | null) -> Error ":path cannot be empty"
        | ValueSome value when isValidPathAndQuery value -> Ok value
        | _ -> Error "Invalid :path pseudo-header field"


    let fromState (state: State) : Result<HeaderFields, string> =
        match state.Method, state.Scheme, state.Authority, state.Path with
        | ValueSome method, ValueNone, ValueSome authority, path when method = HttpMethod.Connect ->
            match validatePath method "" path with
            | Ok valid -> Ok { Method = method; Scheme = ""; Authority = authority; Path = valid }
            | Error err -> Error err
        | ValueSome method, ValueSome _, ValueSome _, _ when method = HttpMethod.Connect ->
            Error "CONNECT requests must omit :scheme and :path"
        | ValueSome method, ValueSome scheme, ValueSome authority, path ->
            match validatePath method scheme path with
            | Ok valid -> Ok { Method = method; Scheme = scheme; Authority = authority; Path = valid }
            | Error err -> Error err
        | _ ->
            let missingFields =
                [ if state.Method = ValueNone then
                      ":method"
                  if state.Scheme = ValueNone then
                      ":scheme"
                  if state.Authority = ValueNone then
                      ":authority" ]

            String.Join(", ", missingFields)
            |> sprintf "Required pseudo-header fields missing: %s"
            |> Error


let requestHeaderFields (fields: Field list) =
    let rec loop (state: HeaderFields.State) =
        function
        | f :: tail when f.Name = ":method" ->
            match state.Method with
            | ValueSome _ -> Error("Duplicate :method pseudo-header field")
            | ValueNone -> loop { state with Method = ValueSome(HttpMethod.Parse f.Value) } tail
        | f :: tail when f.Name = ":scheme" ->
            match state.Scheme with
            | ValueSome _ -> Error("Duplicate :scheme pseudo-header field")
            | ValueNone -> loop { state with Scheme = ValueSome f.Value } tail
        | f :: tail when f.Name = ":authority" ->
            match state.Authority with
            | ValueSome _ -> Error("Duplicate :authority pseudo-header field")
            | ValueNone -> loop { state with Authority = ValueSome f.Value } tail
        | f :: tail when f.Name = ":path" ->
            match state.Path with
            | ValueSome _ -> Error("Duplicate :path pseudo-header field")
            | ValueNone -> loop { state with Path = ValueSome f.Value } tail
        | tail ->
            match HeaderFields.fromState state with
            | Error err -> Error err
            | Ok header ->
                match Validate.requestHeaderFields tail with
                | Error err -> Error err
                | Ok valid -> Ok(struct (header, valid))

    loop HeaderFields.emptyState fields
