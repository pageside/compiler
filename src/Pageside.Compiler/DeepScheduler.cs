using System.Collections.Concurrent;

namespace Pageside.Compiler;

/// <summary>
/// Runs tasks on threads with a large stack. Code that a program has written can have thousands of expressions inside each other, and
/// .NET stops the whole process if the stack ends.
/// </summary>
internal sealed class DeepScheduler : TaskScheduler
{
    private const int StackSize = 256 * 1024 * 1024;

    // A file that is smaller than this fits on an ordinary stack.
    private const int SmallSource = 5_000;

    [ThreadStatic]
    private static bool s_isDeep;

    private readonly BlockingCollection<Task> _tasks = [];
    private int _threads, _idle;

    public static new DeepScheduler Default { get; } = new();

    public override int MaximumConcurrencyLevel => Environment.ProcessorCount;

    public static Task<T> Run<T>(Func<Task<T>> run) => Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Default).Unwrap();

    public static Task Run(Func<Task> run) => Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Default).Unwrap();

    /// <summary>Runs something that goes through the source, and waits for it.</summary>
    public static T Run<T>(string source, Func<T> run) => s_isDeep || source.Length < SmallSource ? run()
        : Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Default).GetAwaiter().GetResult();

    protected override void QueueTask(Task task)
    {
        _tasks.Add(task);
        if (Volatile.Read(ref _idle) >= _tasks.Count)
        {
            return;
        }

        if (Interlocked.Increment(ref _threads) <= MaximumConcurrencyLevel)
        {
            new Thread(Work, StackSize) { IsBackground = true, Name = "Pageside.Compiler" }.Start();
        }
        else
        {
            Interlocked.Decrement(ref _threads);
        }
    }

    private void Work()
    {
        s_isDeep = true;
        while (true)
        {
            Interlocked.Increment(ref _idle);
            var task = _tasks.Take();
            Interlocked.Decrement(ref _idle);
            TryExecuteTask(task);
        }
    }

    // A thread that waits for something in the queue has to run it. Otherwise all threads could wait for what nobody is left to do. The one
    // that then finds it in the queue does nothing, since a task only runs once.
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => s_isDeep && TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => _tasks.ToArray();
}
