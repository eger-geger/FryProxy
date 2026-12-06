namespace FryProxy.IO.BufferedParser

open System
open System.IO.Pipelines
open System.Threading.Tasks
open FryProxy.IO

type ParseError(message: string) =
    inherit Exception(message)

[<AutoOpen>]
module ParseError =
    let (|ParseError|_|) (ex: exn) =
        match ex with
        | :? ParseError as pe -> ValueSome pe.Message
        | _ -> ValueNone

[<Struct>]
type ParseState =
    | Running of Offset: uint32
    | Yielded of Paused: IConsumable

type 'a ParseResult = (struct (ParseState * 'a)) ValueTask
type 'a Parser = (struct (PipeReader * ParseState)) -> 'a ParseResult
type 'a StrictParser = (struct (PipeReader * uint32)) -> 'a ParseResult

module ParseResult =

    let inline unit a : 'a ParseResult = ValueTask.FromResult a

    let inline liftTask (task: 'a Task) = ValueTask<'a>(task)

    let inline error msg : 'a ParseResult =
        ValueTask.FromException<_>(ParseError msg)

    let inline bind (binder: 'a -> 'b ValueTask) (valueTask: 'a ValueTask) =
        liftTask
        <| task {
            let! res = valueTask
            return! binder res
        }

    let inline map fn = fn >> ValueTask.FromResult |> bind
