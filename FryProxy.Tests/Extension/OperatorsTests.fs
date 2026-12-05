namespace FryProxy.Tests.Extension

open FryProxy.Extension
open FsUnit
open NUnit.Framework

type OperatorsTests() =

    [<Test>]
    member _.fstvReturnsFirstElement() =
        fstv (struct (42, "value")) |> should equal 42

    [<Test>]
    member _.sndvReturnsSecondElement() =
        sndv (struct ("value", 42)) |> should equal 42
