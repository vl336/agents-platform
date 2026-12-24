using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Data.UnitOfWork;

internal sealed class ControlPlaneUnitOfWorkFactory(
    IDbContextFactory<ControlPlaneDbContext> dbContextFactory)
    : UnitOfWorkFactory<ControlPlaneDbContext, IControlPlaneUnitOfWork>(dbContextFactory)
{
    protected override IControlPlaneUnitOfWork CreateUnitOfWork(ControlPlaneDbContext context) =>
        new ControlPlaneUnitOfWork(context);
}
