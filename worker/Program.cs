using System.Reflection;

// Everything happens in CodeLogic. See Framework/Application/Plugins/Secure/Worker.cs.
var run = Assembly.Load("CodeLogic")
    .GetType("CodeLogic.Framework.Application.Plugins.Secure.Worker", throwOnError: true)!
    .GetMethod("RunAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
return await (Task<int>)run.Invoke(null, [args])!;
