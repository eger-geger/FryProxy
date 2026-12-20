module FryProxy.Tests.Http.ReasonPhraseTests

open System.Buffers
open System.Text
open NUnit.Framework
open FryProxy.Http
open FsUnitTyped

let private ascii (value: string) = Encoding.ASCII.GetBytes value

let private decodeCases =
    let tc name (reasonPhrase: byte array) (expected: string voption) =
        TestCaseData(reasonPhrase).Returns(expected).SetName(name)

    [ tc "empty reason phrase" (ascii "") (ValueSome "")
      tc "visible ASCII reason phrase" (ascii "Not Found") (ValueSome "Not Found")
      tc "reason phrase whitespace" (ascii "Not\tFound") (ValueSome "Not\tFound")
      tc "reason phrase obs-text" [| 0x80uy |] (ValueSome "\u0080")
      tc "control in reason phrase" [| 1uy |] ValueNone
      tc "DEL in reason phrase" [| 0x7Fuy |] ValueNone ]

[<TestCaseSource(nameof decodeCases)>]
let testTryDecode (reasonPhrase: byte array) =
    ReasonPhrase.tryDecode (ReadOnlySequence reasonPhrase)
