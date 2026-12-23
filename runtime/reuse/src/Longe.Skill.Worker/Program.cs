using Longe.AppWorker;
using Longe.Skill.Worker;

// D-78, D-99, R-7 (semantics/skills). The core of the skill library, in a process of its own. Longe never loads it.
return await WorkerConnection.RunAsync((home,_) =>
{
    var shelf = new SkillShelf(home);
    return Task.FromResult<WorkerAnswer>(shelf.AnswerAsync);
});
