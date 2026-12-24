using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using TournamentAssistantServer.Database;
using TournamentAssistantServer.PacketService.Attributes;
using TournamentAssistantServer.Sockets;
using TournamentAssistantServer.Utilities;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using TournamentAssistantShared.Models.Packets;
using TournamentAssistantShared.Utilities;
using Module = TournamentAssistantServer.PacketService.Models.Module;

/**
 * Created by Moon on 4/16/2024
 * Inspired by my Kik Client, which was
 * in turn inspired by Discord.NET, this
 * allows us to use attributes to specify permission
 * requirements and such
 */

namespace TournamentAssistantServer.PacketService
{
    public class PacketService
    {
        private List<Module> Modules { get; set; } = new List<Module>();
        private TAServer Server { get; set; }
        private AuthorizationService AuthorizationService { get; set; }
        private DatabaseService DatabaseService { get; set; }
        private OAuthServer OAuthServer { get; set; }
        private IServiceProvider Services { get; set; }

        public PacketService(TAServer server, AuthorizationService authorizationService, DatabaseService databaseService, OAuthServer oAuthServer)
        {
            AuthorizationService = authorizationService;
            DatabaseService = databaseService;
            OAuthServer = oAuthServer;
            Server = server;
            Server.RegisterHandlerService(this);
        }

        /// <summary>
        /// Initializes the CommandServices by searching the provided assembly for
        /// the relevant attributes and building the corresponding model list
        /// </summary>
        /// <param name="assembly">The assembly to be searched for command modules</param>
        public void Initialize(Assembly assembly, IServiceProvider services = null)
        {
            Services = services;

            foreach (var type in assembly.GetTypes())
            {
                if (type.IsClass)
                {
                    var moduleAttribute = type.GetCustomAttribute<Attributes.Module>();
                    if (moduleAttribute != null)
                    {
                        var handlersInModule = new List<Models.PacketHandler>();
                        foreach (var method in type.GetMethods())
                        {
                            var handlerAttribute = method.GetCustomAttribute<PacketHandler>();
                            if (handlerAttribute != null)
                            {
                                var parameterTypes = method.GetParameters().Select(x => x.ParameterType);
                                handlersInModule.Add(new Models.PacketHandler(method, handlerAttribute.SwitchType, parameterTypes.ToList()));
                            }
                        }

                        Modules.Add(new Module(type.Name, type, moduleAttribute.PacketType, moduleAttribute.GetSwitchType, handlersInModule));
                    }
                }
            }
        }

        /// <summary>
        /// Parses a packet and invokes the appropriate registered commands.
        /// </summary>
        /// <param name="packet">The packet to parse</param>
        /// <returns></returns>
        public async Task ParseMessage(ConnectedUser user, Packet packet)
        {
            User userFromToken = null;
            AuthorizationService.TokenKind tokenKind = AuthorizationService.TokenKind.None;
            var tokenIsReadonly = packet.Token == "readonly";
            var tokenWasVerified = !tokenIsReadonly && AuthorizationService.VerifyUser(packet.Token, user, out userFromToken, out tokenKind);
            if (tokenWasVerified && userFromToken?.ClientType == User.ClientTypes.Player) user.isGameClient = true;

            if (tokenIsReadonly)
            {
                tokenKind = AuthorizationService.TokenKind.Readonly;
                userFromToken = new User
                {
                    Guid = user.id.ToString(),
                    ClientType = User.ClientTypes.WebsocketConnection,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = "",
                        Username = "",
                        AvatarUrl = ""
                    }
                };
            }

            // Handle method attributes
            async Task HandleAttributes(Models.PacketHandler handler, Func<Task> runIfNoActionNeeded)
            {
                // Check that the command can be accessed by this type of user
                if (!(handler.Method.GetCustomAttribute(typeof(AllowFromPlayer)) != null && tokenWasVerified && userFromToken.ClientType == User.ClientTypes.Player) &&
                    !(handler.Method.GetCustomAttribute(typeof(AllowFromWebsocket)) != null && tokenWasVerified && userFromToken.ClientType == User.ClientTypes.WebsocketConnection) &&
                    !(handler.Method.GetCustomAttribute(typeof(AllowFromReadonly)) != null && tokenIsReadonly) &&
                    !(tokenKind == AuthorizationService.TokenKind.BeatKhanaAuthoritative && tokenWasVerified) &&
                    !(handler.Method.GetCustomAttribute(typeof(AllowUnauthorized)) != null))
                {
                    Server.PendingOAuthUsersPacketIds[user.id.ToString()] = packet.Id;

                    // If the packet failed all of the above cases, the user needs to be authorized
                    await Server.Send(user.id, new Packet
                    {
                        Command = new Command
                        {
                            // Empty when Discord OAuth isn't configured (the usual case now that sign-in is BeatKhana)
                            DiscordAuthorize = OAuthServer?.GetOAuthUrl(user.id.ToString()) ?? string.Empty
                        }
                    });
                    return;
                }

                // If we got this far, the user has successfully authorized, so we can remove them from the list
                if (tokenWasVerified)
                {
                    Server.PendingOAuthUsersPacketIds.Remove(user.id.ToString());
                }

                if (!EndpointAccessPolicy.IsEnabled(DatabaseService, handler.Method, EndpointAccessPolicy.GetTransport(userFromToken, user)))
                {
                    await Server.Send(user.id, new Packet
                    {
                        Response = new Response
                        {
                            Type = Response.ResponseType.Fail,
                            RespondingToPacketId = packet.Id,
                        }
                    });
                    return;
                }

                var globalAccessAttribute = handler.Method.GetCustomAttribute<RequireGlobalAccess>();
                if (globalAccessAttribute != null)
                {
                    using var globalConfiguration = DatabaseService.NewGlobalConfigurationDatabaseContext();
                    var discordId = userFromToken?.discord_info?.UserId;
                    var hasGlobalAccess = globalAccessAttribute.Requirement == GlobalAccessRequirement.FullAccess
                        ? globalConfiguration.HasFullAccess(discordId)
                        : globalConfiguration.CanManageEndpoints(discordId);
                    if (!hasGlobalAccess)
                    {
                        await Server.Send(user.id, new Packet
                        {
                            Response = new Response
                            {
                                Type = Response.ResponseType.Fail,
                                RespondingToPacketId = packet.Id,
                            }
                        });
                        return;
                    }
                }

                // If the command requires a permission, check that the user has that
                // permission for the tournament
                var permissionAttribute = handler.Method.GetCustomAttribute<RequirePermission>();
                if (permissionAttribute != null)
                {
                    using var tournamentDatabase = DatabaseService.NewTournamentDatabaseContext();
                    var tournamentId = permissionAttribute.GetTournamentId(packet);
                    var _debugUserRoles = "";
                    var _debugUserPermissions = "";
                    bool hasPermission;
                    if (AuthoritativeAccessPolicy.HasTournamentAccess(tokenKind, tournamentId, tournamentDatabase))
                    {
                        hasPermission = true;
                        _debugUserRoles = "BeatKhana authoritative server";
                        _debugUserPermissions = "*";
                    }
                    else if (userFromToken?.IsMock == true)
                    {
                        var mockTournament = tournamentDatabase.Tournaments.FirstOrDefault(x => !x.Old && x.Guid == tournamentId);

                        // We want to keep mock players as close to real Players as we can, but they *do* need these two extra permissions for QOL
                        var mockPlayerPermissions = Constants.DefaultRoles.GetPlayer(tournamentId).Permissions;
                        mockPlayerPermissions.Add(Permissions.PermissionValues.AddUserToMatch);
                        mockPlayerPermissions.Add(Permissions.PermissionValues.RemoveUserFromMatch);
                        hasPermission = mockTournament?.AllowMockClients == true &&
                            mockPlayerPermissions.Contains(permissionAttribute.RequiredPermission);
                        _debugUserRoles = "Mock Player";
                        _debugUserPermissions = string.Join(", ", mockPlayerPermissions);
                    }
                    else
                    {
                        // First check Discord, then the game-platform account.
                        hasPermission = (userFromToken?.discord_info != null &&
                            tournamentDatabase.IsUserAuthorized(tournamentId, userFromToken.discord_info.UserId, Permissions.FromValue(permissionAttribute.RequiredPermission))) ||
                            tournamentDatabase.IsUserAuthorized(tournamentId, userFromToken?.PlatformId, Permissions.FromValue(permissionAttribute.RequiredPermission), out _debugUserRoles, out _debugUserPermissions);
                    }

                    if (!hasPermission)
                    {
                            // Okay, so, I'm doing this on purpose because it's really not as bad as it seems;
                            // Technically, not every packet that can fail due to insufficient permissions is a Request,
                            // and therefore the user might not be expecting a Response... But for now, I say "close enough."
                            // If you look at it, Events are technically Requests, so that's fine. Pushes don't expect responses
                            // by default (and there's only one, and it requires no permissions [and yes, that should be addressed someday,
                            // and probably should not exist as a Push]), ForwardingPackets are only used by Players, and don't require a
                            // permission (again... Keep an eye on this one. Probably should be doing those as Responses? Maybe).
                            // Tldr: Most everything is a Request already, so this being a Response is...
                            // Good enough. ¯\_(ツ)_/¯ Sue me.
                            await Server.Send(user.id, new Packet
                            {
                                Response = new Response
                                {
                                    Type = Response.ResponseType.Fail,
                                    RespondingToPacketId = packet.Id,
                                    //Message = $"You ({userFromToken.Name ?? userFromToken.discord_info?.Username} - {{{userFromToken.Guid}}}) do not have the required permission ({permissionAttribute.RequiredPermission})\n" +
                                    //    $"You have:\n" +
                                    //    $"Roles: {_debugUserRoles}\n" +
                                    //    $"Permissions: {_debugUserPermissions}",
                                    permission_error = new Response.PermissionError
                                    {
                                        RequiredPermission = permissionAttribute.RequiredPermission,
                                        CurrentRoles = _debugUserRoles,
                                        CurrentPermissions = _debugUserPermissions
                                    }
                                }
                            });
                            return;
                    }
                }

                await runIfNoActionNeeded();
            }

            // If a method is async, return the Task. If not, invoke and return CompletedTask
            async Task InvokeMethodAsAsync(MethodInfo method, object instance, params object[] parameters)
            {
                try
                {
                    Response response = null;

                    if (method.ReturnType.Name == typeof(ActionResult<>).Name)
                    {
                        response = new Response();

                        var actionResult = method.Invoke(instance, parameters);
                        var objectResult = actionResult.GetProperty("Result");
                        var value = objectResult?.GetProperty("Value") ?? actionResult.GetProperty("Value");

                        // If the value we extracted from the ActionResult is just a Response, we'll just use that.
                        // Otherwise, if the ActionResult's generic type was a Response subtype, 
                        // take the extracted value from above and set it to the associated property of Result.
                        if (value is Response)
                        {
                            response = value as Response;
                        }
                        else
                        {
                            // Set the property with the result value
                            // TODO: Is there a better way to type this? We should see if we can instantiate an ActionResult<> from a dynamic type
                            var (associatedProperty, _) = response.FindProperty(method.ReturnType.GenericTypeArguments[0], 3);
                            associatedProperty.SetValue(response, value);
                        }

                        // Assuming Value is a Response
                        if (objectResult == null || objectResult is OkObjectResult)
                        {
                            response.Type = Response.ResponseType.Success;
                        }
                        else
                        {
                            response.Type = Response.ResponseType.Fail;
                        }
                    }
                    // TODO: !!!!!!! Both of these can resolve to Task`1
                    // To test: remove ActionResult<> from GetBotTokensForUser and watch the fireworks
                    else if (method.ReturnType.Name == typeof(Task<ActionResult>).Name)
                    {
                        var task = method.Invoke(instance, parameters) as Task;
                        await task;

                        response = new Response();

                        // GenericTypeArguments[0] = ActionResult<>
                        // GenericTypeArguments[0] = Response.Connect OR Response
                        var actionResult = task.GetProperty("Result");
                        var objectResult = actionResult.GetProperty("Result");
                        var value = objectResult?.GetProperty("Value") ?? actionResult.GetProperty("Value");

                        // If the value we extracted from the ActionResult is just a Response, we'll just use that.
                        // Otherwise, if the ActionResult's generic type was a Response subtype, 
                        // take the extracted value from above and set it to the associated property of Result.
                        if (value is Response)
                        {
                            response = value as Response;
                        }
                        else
                        {
                            var (associatedProperty, _) = response.FindProperty(method.ReturnType.GenericTypeArguments[0].GenericTypeArguments[0], 3);
                            associatedProperty.SetValue(response, value);
                        }

                        // Assuming Value is a Response
                        if (objectResult == null || objectResult is OkObjectResult)
                        {
                            response.Type = Response.ResponseType.Success;
                        }
                        else
                        {
                            response.Type = Response.ResponseType.Fail;
                        }
                    }
                    else
                    {
                        method.Invoke(instance, parameters);
                    }

                    // If the method returns a Response, we should send it back to the sender
                    if (response != null)
                    {
                        response.RespondingToPacketId = packet.Id; // TODO: I think this should replace a LOT of lines in Events.cs once we update it
                        await Server.Send(Guid.Parse(userFromToken.Guid), new Packet
                        {
                            Response = response
                        });
                    }
                }
                catch (Exception e)
                {
                    Logger.Error(e);
                }
            }

            foreach (var module in Modules.Where(x => x.PacketType == packet.packetCase))
            {
                var switchType = module.GetSwitchType(packet);

                // For every handler that has a matching type...
                foreach (var handler in module.Handlers.Where(x => x.SwitchType == switchType))
                {
                    var parameters = new List<object>();
                    var expectedParameters = new List<Type>(handler.Parameters);
                    var incompatibleParameterType = false;

                    // Here we provide requested parameters for handlers
                    for (var i = 0; i < expectedParameters.Count && !incompatibleParameterType; i++)
                    {
                        if (expectedParameters[i] == typeof(User))
                        {
                            parameters.Add(userFromToken);
                        }
                        else if (expectedParameters[i] == typeof(Packet))
                        {
                            parameters.Add(packet);
                        }
                        else
                        {
                            // If it wasn't a user or a packet, it could be a specific packet type. Let's see if we can find something that matches...
                            if (expectedParameters[i].IsClass)
                            {
                                var (foundProperty, foundObj) = packet.FindProperty(expectedParameters[i], 3);
                                if (foundProperty != null)
                                {
                                    parameters.Add(foundProperty.GetValue(foundObj));
                                    continue;
                                }
                            }

                            Logger.Error($"{module.Name} module's {handler.Method.Name} handler has incompatible parameter: {expectedParameters[i].GetType()}");
                            incompatibleParameterType = true;
                        }
                    }

                    if (!incompatibleParameterType)
                    {
                        await HandleAttributes(handler, async () =>
                        {
                            var context = new ExecutionContext(Modules, userFromToken, packet, tokenKind);
                            var instantiatedModule = module.Type.CreateWithServices(Services, context);
                            await InvokeMethodAsAsync(handler.Method, instantiatedModule, parameters.ToArray());
                        });
                    }
                }
            }
        }
    }
}
