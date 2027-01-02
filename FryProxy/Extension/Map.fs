[<AutoOpen>]
module FryProxy.Extension.Map

type Map<'Key, 'Value when 'Key: comparison> with

    static member inline tryFindValue key (map: Map<'Key, 'Value>) =
        let mutable value = Unchecked.defaultof<'Value>

        if map.TryGetValue(key, &value) then
            ValueSome value
        else
            ValueNone
