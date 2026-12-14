[<AutoOpen>]
module FryProxy.Extension.Task

open System.Threading.Tasks

type Task with

    member inline this.AsUnit() =
        task {
            do! this
            return ()
        }
