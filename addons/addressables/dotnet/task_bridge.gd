extends RefCounted
## Internal coroutine completion adapter for the main-thread C# facade.

var is_done := false
var result: Variant


func run(target: Object, method: StringName, arguments: Array) -> void:
	result = await target.callv(method, arguments)
	is_done = true
