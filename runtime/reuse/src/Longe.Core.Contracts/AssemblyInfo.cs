using System.Runtime.CompilerServices;

// #125：只保留本仓复用区实际使用的友元声明，去掉 21 条指向未迁入程序集的声明。
[assembly: InternalsVisibleTo("Longe.Core.Session")]
