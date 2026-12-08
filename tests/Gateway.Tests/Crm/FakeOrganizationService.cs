using System.ServiceModel;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace Gateway.Tests.Crm;

/// <summary>
/// A hand-written Dataverse stand-in. Queries are answered from canned collections by entity name and
/// recorded; creates enforce primary keys like Dataverse does; everything else is not implemented.
/// </summary>
public sealed class FakeOrganizationService : IOrganizationServiceAsync2
{
    public Dictionary<string, List<Entity>> Results { get; } = [];
    public List<QueryExpression> Queries { get; } = [];
    public List<Entity> Created { get; } = [];
    public List<OrganizationRequest> Executed { get; } = [];
    public List<EntityReference> Deleted { get; } = [];
    /// <summary>Columns that exist, as "entity.attribute"; RetrieveAttributeRequest for others is not found.</summary>
    public HashSet<string> Attributes { get; } = [];

    /// <summary>When set, every call throws this.</summary>
    public Exception? Fail { get; set; }

    public int Calls => Queries.Count + Created.Count + Executed.Count + Deleted.Count;

    public static FaultException<OrganizationServiceFault> Fault(int code, string message = "Generic SQL error.") =>
        new(new OrganizationServiceFault { ErrorCode = code, Message = message }, new FaultReason(message));

    public Task<EntityCollection> RetrieveMultipleAsync(QueryBase query, CancellationToken cancellationToken)
    {
        if (Fail is not null) throw Fail;
        var q = (QueryExpression)query;
        Queries.Add(q);
        return Task.FromResult(new EntityCollection(Results.GetValueOrDefault(q.EntityName) ?? []));
    }

    public Task<Guid> CreateAsync(Entity entity, CancellationToken cancellationToken)
    {
        if (Fail is not null) throw Fail;
        if (Created.Any(e => e.LogicalName == entity.LogicalName && e.Id == entity.Id))
            throw Fault(-2147220937, "Cannot insert duplicate key.");
        Created.Add(entity);
        return Task.FromResult(entity.Id);
    }

    public Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, CancellationToken cancellationToken)
    {
        if (Fail is not null) throw Fail;
        Executed.Add(request);
        if (request is RetrieveAttributeRequest ra && !Attributes.Contains($"{ra.EntityLogicalName}.{ra.LogicalName}"))
            throw Fault(-2147220969, "Could not find attribute.");
        if (request is UpsertRequest)
        {
            var response = new UpsertResponse();
            response.Results["RecordCreated"] = true;
            return Task.FromResult<OrganizationResponse>(response);
        }
        return Task.FromResult(new OrganizationResponse());
    }

    public Task DeleteAsync(string entityName, Guid id, CancellationToken cancellationToken)
    {
        if (Fail is not null) throw Fail;
        Deleted.Add(new EntityReference(entityName, id));
        return Task.CompletedTask;
    }

    // Not used by the adapter.
    public Task<Entity> CreateAndReturnAsync(Entity entity, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task UpdateAsync(Entity entity, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task AssociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task DisassociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities, CancellationToken cancellationToken) => throw new NotImplementedException();
    public Task<Guid> CreateAsync(Entity entity) => throw new NotImplementedException();
    public Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet) => throw new NotImplementedException();
    public Task UpdateAsync(Entity entity) => throw new NotImplementedException();
    public Task DeleteAsync(string entityName, Guid id) => throw new NotImplementedException();
    public Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request) => throw new NotImplementedException();
    public Task AssociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotImplementedException();
    public Task DisassociateAsync(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotImplementedException();
    public Task<EntityCollection> RetrieveMultipleAsync(QueryBase query) => throw new NotImplementedException();
    public Guid Create(Entity entity) => throw new NotImplementedException();
    public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) => throw new NotImplementedException();
    public void Update(Entity entity) => throw new NotImplementedException();
    public void Delete(string entityName, Guid id) => throw new NotImplementedException();
    public OrganizationResponse Execute(OrganizationRequest request) => throw new NotImplementedException();
    public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotImplementedException();
    public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotImplementedException();
    public EntityCollection RetrieveMultiple(QueryBase query) => throw new NotImplementedException();
}
