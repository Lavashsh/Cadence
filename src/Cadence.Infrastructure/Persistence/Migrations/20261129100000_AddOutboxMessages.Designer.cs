using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Cadence.Infrastructure.Persistence;

#nullable disable

namespace Cadence.Infrastructure.Persistence.Migrations;

[DbContext(typeof(CadenceDbContext))]
[Migration("20261129100000_AddOutboxMessages")]
partial class AddOutboxMessages
{
}
