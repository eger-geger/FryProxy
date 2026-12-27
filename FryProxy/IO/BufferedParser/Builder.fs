namespace FryProxy.IO.BufferedParser

/// Buffered parser expression builder.
type BufferedParserBuilder() =
    member inline _.Bind([<InlineIfLambda>] parser: 'a Parser, [<InlineIfLambda>] binder) : 'b Parser =
        Parser.bind binder parser

    member inline _.Return a = Parser.unit a

    member inline _.ReturnFrom p = p

    member inline _.Zero() = Parser.unit ()

    member inline _.Delay([<InlineIfLambda>] generator: unit -> 'a Parser) = generator ()

    member inline _.While([<InlineIfLambda>] guard: unit -> bool, [<InlineIfLambda>] body: unit Parser) : unit Parser =
        fun struct (reader, state) ->
            ValueTask.ofTask
            <| task {
                let mutable state' = state

                while guard () do
                    let! next, _ = body (reader, state')
                    state' <- next

                return struct (state', ())
            }


[<AutoOpen>]
module Global =

    /// Buffered parser expression.
    let bufferedParser = BufferedParserBuilder()
