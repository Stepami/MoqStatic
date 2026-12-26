using MongoDB.Driver;

namespace Demo;

public sealed class User;

public sealed class PriceSource
{
    public int Read(int id) => id + 1;
}

public sealed class Service(PriceSource source)
{
    public Guid NewId() => Guid.NewGuid();

    public int Price(int id) => source.Read(id);

    public async Task<bool> TryAdd(IMongoCollection<User> users, IClientSessionHandle session,
        FilterDefinition<User> filter, User user, CancellationToken token)
    {
        if (await users.Find(session, filter).FirstOrDefaultAsync(token) != null)
            return false;

        try
        {
            await users.InsertOneAsync(session, user, cancellationToken: token);
            return true;
        }
        catch (MongoException)
        {
            return false;
        }
    }
}
