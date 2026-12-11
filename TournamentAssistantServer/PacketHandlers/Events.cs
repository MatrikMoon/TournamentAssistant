using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TournamentAssistantServer.ASP.Attributes;
using TournamentAssistantServer.Database;
using TournamentAssistantServer.PacketService;
using TournamentAssistantServer.PacketService.Attributes;
using TournamentAssistantServer.Utilities;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using TournamentAssistantShared.Models.Packets;
using static TournamentAssistantShared.Permissions;
using Packets = TournamentAssistantShared.Models.Packets;

namespace TournamentAssistantServer.PacketHandlers
{
    [ApiController]
    [Route("api/[controller]/[action]")]
    [Module(Packet.packetOneofCase.Request, "packet.Request.TypeCase")]
    public class Events : ControllerBase
    {
        public ExecutionContext ExecutionContext { get; set; }
        public TAServer TAServer { get; set; }
        public StateManager StateManager { get; set; }
        public DatabaseService DatabaseService { get; set; }

        private bool CanGrantPermissions(string tournamentId, IEnumerable<string> permissions, User user)
        {
            var requested = permissions.Distinct().ToArray();
            var knownPermissions = Permissions.GetAllPermissions().ToDictionary(x => x.Value);
            if (requested.Any(x => !knownPermissions.ContainsKey(x)))
            {
                return false;
            }

            using var database = DatabaseService.NewTournamentDatabaseContext();
            if (AuthoritativeAccessPolicy.HasTournamentAccess(ExecutionContext.TokenKind, tournamentId, database))
            {
                return true;
            }

            var accountIds = new[] { user?.discord_info?.UserId, user?.PlatformId }
                .Where(x => !string.IsNullOrWhiteSpace(x));
            return requested.All(permission => accountIds.Any(accountId =>
                database.IsUserAuthorized(tournamentId, accountId, knownPermissions[permission])));
        }

        private async Task SendCannotGrantPermissions(User user, Tournament tournament)
        {
            if (!Guid.TryParse(user?.Guid, out var userGuid))
            {
                return;
            }
            await TAServer.Send(userGuid, new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Fail,
                    RespondingToPacketId = ExecutionContext.Packet?.Id,
                    update_tournament = new Response.UpdateTournament
                    {
                        Message = "You cannot grant a permission that you do not have",
                        Tournament = tournament,
                    },
                },
            });
        }

        [AllowFromPlayer]
        [AllowFromWebsocket]
        [PacketHandler((int)Packets.Request.TypeOneofCase.update_user)]
        [HttpPut]
        public async Task UpdateUser([FromBody] Request.UpdateUser updateUser, [FromUser] User user)
        {
            // Users may only update their own state
            if (user.Guid != updateUser.User.Guid)
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_user = new Response.UpdateUser
                        {
                            Message = "You may only update your own user",
                            User = updateUser.User
                        }
                    }
                });
                return;
            }

            await StateManager.UpdateUser(updateUser.TournamentId, updateUser.User);

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    update_user = new Response.UpdateUser
                    {
                        Message = "Successfully updated user",
                        User = updateUser.User
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.CreateMatch)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.create_match)]
        [HttpPost]
        public async Task CreateMatch([FromBody] Request.CreateMatch createMatch, [FromUser] User user)
        {
            var match = await StateManager.CreateMatch(createMatch.TournamentId, createMatch.Match);

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    create_match = new Response.CreateMatch
                    {
                        Message = "Successfully created match",
                        Match = match
                    }
                }
            });
        }

        [AllowFromPlayer]
        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.AddUserToMatch)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.add_user_to_match)]
        [HttpPost]
        public async Task AddUserToMatch([FromBody] Request.AddUserToMatch updateMatch, [FromUser] User user)
        {
            if (user.ClientType == TournamentAssistantShared.Models.User.ClientTypes.Player && (!user.IsMock || updateMatch.UserId != user.Guid))
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch { Message = "Players may only add their own mock client to a match" }
                    }
                });
                return;
            }

            var existingMatch = StateManager.GetMatch(updateMatch.TournamentId, updateMatch.MatchId);
            if (existingMatch != null)
            {
                existingMatch.AssociatedUsers.Add(updateMatch.UserId);

                await StateManager.UpdateMatch(updateMatch.TournamentId, existingMatch);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch
                        {
                            Message = "Successfully updated match",
                            Match = existingMatch
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch
                        {
                            Message = "Match does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromPlayer]
        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.RemoveUserFromMatch)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.remove_user_from_match)]
        [HttpPut]
        public async Task RemoveUserFromMatch([FromBody] Request.RemoveUserFromMatch updateMatch, [FromUser] User user)
        {
            if (user.ClientType == TournamentAssistantShared.Models.User.ClientTypes.Player && (!user.IsMock || updateMatch.UserId != user.Guid))
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch { Message = "Players may only remove their own mock client from a match" }
                    }
                });
                return;
            }

            var existingMatch = StateManager.GetMatch(updateMatch.TournamentId, updateMatch.MatchId);
            if (existingMatch != null)
            {
                existingMatch.AssociatedUsers.RemoveAll(x => x == updateMatch.UserId);

                await StateManager.UpdateMatch(updateMatch.TournamentId, existingMatch);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch
                        {
                            Message = "Successfully updated match",
                            Match = existingMatch
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch
                        {
                            Message = "Match does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetMatchLeader)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_match_leader)]
        [HttpPut]
        public async Task SetMatchLeader([FromBody] Request.SetMatchLeader updateMatch, [FromUser] User user)
        {
            var existingMatch = StateManager.GetMatch(updateMatch.TournamentId, updateMatch.MatchId);
            if (existingMatch != null)
            {
                existingMatch.Leader = updateMatch.UserId;

                await StateManager.UpdateMatch(updateMatch.TournamentId, existingMatch);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch
                        {
                            Message = "Successfully updated match",
                            Match = existingMatch
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch
                        {
                            Message = "Match does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetMatchMap)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_match_map)]
        [HttpPut]
        public async Task SetMatchMap([FromBody] Request.SetMatchMap updateMatch, [FromUser] User user)
        {
            var existingMatch = StateManager.GetMatch(updateMatch.TournamentId, updateMatch.MatchId);
            if (existingMatch != null)
            {
                existingMatch.SelectedMap = updateMatch.Map;

                await StateManager.UpdateMatch(updateMatch.TournamentId, existingMatch);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch
                        {
                            Message = "Successfully updated match",
                            Match = existingMatch
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_match = new Response.UpdateMatch
                        {
                            Message = "Match does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.DeleteMatch)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.delete_match)]
        [HttpPut]
        public async Task DeleteMatch([FromBody] Request.DeleteMatch deleteMatch, [FromUser] User user)
        {
            var match = await StateManager.DeleteMatch(deleteMatch.TournamentId, deleteMatch.MatchId);

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    delete_match = new Response.DeleteMatch
                    {
                        Message = "Successfully deleted match",
                        Match = match
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.CreateQualifier)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.create_qualifier_event)]
        [HttpPost]
        public async Task CreateQualifier([FromBody] Request.CreateQualifierEvent createQualifier, [FromUser] User user)
        {
            if (createQualifier.Event.StartTime.HasValue && createQualifier.Event.EndTime.HasValue &&
                createQualifier.Event.StartTime.Value >= createQualifier.Event.EndTime.Value)
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        create_qualifier_event = new Response.CreateQualifierEvent
                        {
                            Message = "Qualifier end time must be after its start time"
                        }
                    }
                });
                return;
            }

            var qualifier = await StateManager.CreateQualifier(createQualifier.TournamentId, createQualifier.Event);

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    create_qualifier_event = new Response.CreateQualifierEvent
                    {
                        Message = "Successfully created qualifier",
                        Qualifier = qualifier
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetQualifierName)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_qualifier_name)]
        [HttpPut]
        public async Task SetQualifierName([FromBody] Request.SetQualifierName updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            if (existingQualifier != null)
            {
                existingQualifier.Name = updateQualifier.QualifierName;

                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Successfully updated qualifier",
                            Qualifier = existingQualifier
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Qualifier does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetQualifierImage)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_qualifier_image)]
        [HttpPut]
        public async Task SetQualifierImage([FromBody] Request.SetQualifierImage updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            if (existingQualifier != null)
            {
                existingQualifier.Image = updateQualifier.QualifierImage;

                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Successfully updated qualifier",
                            Qualifier = existingQualifier
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Qualifier does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetQualifierInfoChannel)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_qualifier_info_channel)]
        [HttpPut]
        public async Task SetQualifierInfoChannel([FromBody] Request.SetQualifierInfoChannel updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            if (existingQualifier != null)
            {
                existingQualifier.InfoChannel = updateQualifier.InfoChannel;

                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Successfully updated qualifier",
                            Qualifier = existingQualifier
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Qualifier does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetQualifierFlags)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_qualifier_flags)]
        [HttpPut]
        public async Task SetQualifierFlags([FromBody] Request.SetQualifierFlags updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            if (existingQualifier != null)
            {
                existingQualifier.Flags = updateQualifier.QualifierFlags;

                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Successfully updated qualifier",
                            Qualifier = existingQualifier
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Qualifier does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetQualifierLeaderboardSort)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_qualifier_leaderboard_sort)]
        [HttpPut]
        public async Task SetQualifierLeaderboardSort([FromBody] Request.SetQualifierLeaderboardSort updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            if (existingQualifier != null)
            {
                existingQualifier.Sort = updateQualifier.QualifierLeaderboardSort;

                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Successfully updated qualifier",
                            Qualifier = existingQualifier
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Qualifier does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetQualifierStartTime)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_qualifier_start_time)]
        [HttpPut]
        public async Task SetQualifierStartTime([FromBody] Request.SetQualifierStartTime updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            var valid = existingQualifier != null &&
                (!updateQualifier.StartTime.HasValue || !existingQualifier.EndTime.HasValue ||
                 updateQualifier.StartTime.Value < existingQualifier.EndTime.Value);

            if (valid)
            {
                existingQualifier.StartTime = updateQualifier.StartTime;
                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);
            }

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = valid ? Packets.Response.ResponseType.Success : Packets.Response.ResponseType.Fail,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    update_qualifier_event = new Response.UpdateQualifierEvent
                    {
                        Message = existingQualifier == null
                            ? "Qualifier does not exist"
                            : valid ? "Successfully updated qualifier" : "Qualifier start time must be before its end time",
                        Qualifier = valid ? existingQualifier : null
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetQualifierEndTime)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_qualifier_end_time)]
        [HttpPut]
        public async Task SetQualifierEndTime([FromBody] Request.SetQualifierEndTime updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            var valid = existingQualifier != null &&
                (!updateQualifier.EndTime.HasValue || !existingQualifier.StartTime.HasValue ||
                 existingQualifier.StartTime.Value < updateQualifier.EndTime.Value);

            if (valid)
            {
                existingQualifier.EndTime = updateQualifier.EndTime;
                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);
            }

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = valid ? Packets.Response.ResponseType.Success : Packets.Response.ResponseType.Fail,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    update_qualifier_event = new Response.UpdateQualifierEvent
                    {
                        Message = existingQualifier == null
                            ? "Qualifier does not exist"
                            : valid ? "Successfully updated qualifier" : "Qualifier end time must be after its start time",
                        Qualifier = valid ? existingQualifier : null
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.AddQualifierMaps)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.add_qualifier_maps)]
        [HttpPost]
        public async Task AddQualifierMaps([FromBody] Request.AddQualifierMaps updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            if (existingQualifier != null)
            {
                existingQualifier.QualifierMaps.AddRange(updateQualifier.Maps.Select(x => {
                    x.Guid = Guid.NewGuid().ToString();
                    return x;
                }));

                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Successfully updated qualifier",
                            Qualifier = existingQualifier
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Qualifier does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.UpdateQualifierMap)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.update_qualifier_map)]
        [HttpPut]
        public async Task UpdateQualifierMap([FromBody] Request.UpdateQualifierMap updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            if (existingQualifier != null)
            {
                var replaceIndex = existingQualifier.QualifierMaps.FindIndex(x => x.Guid == updateQualifier.Map.Guid);
                if (replaceIndex == -1)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_qualifier_event = new Response.UpdateQualifierEvent
                            {
                                Message = "Could not find qualifier map with that ID",
                                Qualifier = existingQualifier
                            }
                        }
                    });
                    return;
                }

                existingQualifier.QualifierMaps[replaceIndex] = updateQualifier.Map;

                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Successfully updated qualifier",
                            Qualifier = existingQualifier
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Qualifier does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.RemoveQualifierMap)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.remove_qualifier_map)]
        [HttpPut]
        public async Task RemoveQualifierMap([FromBody] Request.RemoveQualifierMap updateQualifier, [FromUser] User user)
        {
            var existingQualifier = StateManager.GetQualifier(updateQualifier.TournamentId, updateQualifier.QualifierId);
            if (existingQualifier != null)
            {
                existingQualifier.QualifierMaps.RemoveAll(x => x.Guid == updateQualifier.MapId);

                await StateManager.UpdateQualifier(updateQualifier.TournamentId, existingQualifier);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Successfully updated qualifier",
                            Qualifier = existingQualifier
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_qualifier_event = new Response.UpdateQualifierEvent
                        {
                            Message = "Qualifier does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.DeleteQualifier)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.delete_qualifier_event)]
        [HttpPut]
        public async Task DeleteQualifier([FromBody] Request.DeleteQualifierEvent deleteQualifier, [FromUser] User user)
        {
            var qualifier = await StateManager.DeleteQualifier(deleteQualifier.TournamentId, deleteQualifier.QualifierId);

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    delete_qualifier_event = new Response.DeleteQualifierEvent
                    {
                        Message = "Successfully deleted qualifier",
                        Qualifier = qualifier
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [PacketHandler((int)Packets.Request.TypeOneofCase.create_tournament)]
        [HttpPost]
        public async Task CreateTournament([FromBody] Request.CreateTournament createTournament, [FromUser] User user)
        {
            var tournament = await StateManager.CreateTournament(createTournament.Tournament, user);

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    create_tournament = new Response.CreateTournament
                    {
                        Message = "Successfully created tournament",
                        Tournament = tournament
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentName)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_name)]
        [HttpPut]
        public async Task SetTournamentName([FromBody] Request.SetTournamentName updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.TournamentName = updateTournament.TournamentName;

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentImage)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_image)]
        [HttpPut]
        public async Task SetTournamentImage([FromBody] Request.SetTournamentImage updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.TournamentImage = updateTournament.TournamentImage;

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentEnableTeams)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_enable_teams)]
        [HttpPut]
        public async Task SetTournamentEnableTeams([FromBody] Request.SetTournamentEnableTeams updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.EnableTeams = updateTournament.EnableTeams;

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentEnablePools)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_enable_pools)]
        [HttpPut]
        public async Task SetTournamentEnablePools([FromBody] Request.SetTournamentEnablePools updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.EnablePools = updateTournament.EnablePools;

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentEnableReplayStreaming)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_enable_replay_streaming)]
        [HttpPut]
        public async Task SetTournamentEnableReplayStreaming([FromBody] Request.SetTournamentEnableReplayStreaming updateTournament, [FromUser] User user)
        {
            var tournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (tournament == null)
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament { Message = "Tournament does not exist" }
                    }
                });
                return;
            }

            tournament.Settings.EnableReplayStreaming = updateTournament.EnableReplayStreaming;
            await StateManager.UpdateTournamentSettings(tournament);
            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    update_tournament = new Response.UpdateTournament
                    {
                        Message = "Successfully updated tournament",
                        Tournament = tournament
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentEnableReplayRecording)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_enable_replay_recording)]
        [HttpPut]
        public async Task SetTournamentEnableReplayRecording([FromBody] Request.SetTournamentEnableReplayRecording updateTournament, [FromUser] User user)
        {
            var tournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (tournament == null)
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament { Message = "Tournament does not exist" }
                    }
                });
                return;
            }

            // Turning recording off keeps the replays already stored, they expire on their own
            tournament.Settings.EnableReplayRecording = updateTournament.EnableReplayRecording;
            await StateManager.UpdateTournamentSettings(tournament);
            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    update_tournament = new Response.UpdateTournament
                    {
                        Message = "Successfully updated tournament",
                        Tournament = tournament
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentReplayRetention)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_replay_retention)]
        [HttpPut]
        public async Task SetTournamentReplayRetention([FromBody] Request.SetTournamentReplayRetention updateTournament, [FromUser] User user)
        {
            var tournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (tournament == null)
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament { Message = "Tournament does not exist" }
                    }
                });
                return;
            }

            if (!Enum.IsDefined(typeof(ReplayRetention), updateTournament.ReplayRetention))
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament { Message = "Unknown replay retention" }
                    }
                });
                return;
            }

            // Only replays submitted from now on are kept for the new period
            tournament.Settings.ReplayRetention = updateTournament.ReplayRetention;
            await StateManager.UpdateTournamentSettings(tournament);
            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    update_tournament = new Response.UpdateTournament
                    {
                        Message = "Successfully updated tournament",
                        Tournament = tournament
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentAllowMockClients)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_allow_mock_clients)]
        [HttpPut]
        public async Task SetTournamentAllowMockClients([FromBody] Request.SetTournamentAllowMockClients updateTournament, [FromUser] User user)
        {
            var tournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (tournament == null)
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament { Message = "Tournament does not exist" }
                    }
                });
                return;
            }

            tournament.Settings.AllowMockClients = updateTournament.AllowMockClients;
            await StateManager.UpdateTournamentSettings(tournament);
            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    update_tournament = new Response.UpdateTournament
                    {
                        Message = "Successfully updated tournament",
                        Tournament = tournament
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentShowTournamentButton)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_show_tournament_button)]
        [HttpPut]
        public async Task SetTournamentShowTournamentButton([FromBody] Request.SetTournamentShowTournamentButton updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.ShowTournamentButton = updateTournament.ShowTournamentButton;

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentShowQualifierButton)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_show_qualifier_button)]
        [HttpPut]
        public async Task SetTournamentShowQualifierButton([FromBody] Request.SetTournamentShowQualifierButton updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.ShowQualifierButton = updateTournament.ShowQualifierButton;

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentAllowUnauthorizedView)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_allow_unauthorized_view)]
        [HttpPut]
        public async Task SetTournamentAllowUnauthorizedView([FromBody] Request.SetTournamentAllowUnauthorizedView updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.AllowUnauthorizedView = updateTournament.AllowUnauthorizedView;

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentScoreUpdateFrequency)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_score_update_frequency)]
        [HttpPut]
        public async Task SetTournamentScoreUpdateFrequency([FromBody] Request.SetTournamentScoreUpdateFrequency updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.ScoreUpdateFrequency = updateTournament.ScoreUpdateFrequency;

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentBannedMods)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_banned_mods)]
        [HttpPut]
        public async Task SetTournamentBannedMods([FromBody] Request.SetTournamentBannedMods updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                existingTournament.Settings.BannedMods.Clear();
                existingTournament.Settings.BannedMods.AddRange(updateTournament.BannedMods);

                await StateManager.UpdateTournamentSettings(existingTournament);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.AddTournamentRole)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.add_tournament_role)]
        [HttpPost]
        public async Task AddTournamentRole([FromBody] Request.AddTournamentRole updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                if (!CanGrantPermissions(updateTournament.TournamentId, updateTournament.Role.Permissions, user))
                {
                    await SendCannotGrantPermissions(user, existingTournament);
                    return;
                }

                if (existingTournament.Settings.Roles.Any(x => x.RoleId == updateTournament.Role.RoleId))
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Role with that ID already exists",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                updateTournament.Role.Guid = Guid.NewGuid().ToString();
                updateTournament.Role.TournamentId = existingTournament.Guid;
                existingTournament.Settings.Roles.Add(updateTournament.Role);

                await StateManager.AddTournamentRole(existingTournament, updateTournament.Role);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentRoleName)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_role_name)]
        [HttpPut]
        public async Task SetTournamentRoleName([FromBody] Request.SetTournamentRoleName updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingRoleIndex = existingTournament.Settings.Roles.FindIndex(x => x.Guid == updateTournament.RoleId || x.RoleId == updateTournament.RoleId);
                if (existingRoleIndex == -1)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Could not find role with that ID",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                existingTournament.Settings.Roles[existingRoleIndex].Name = updateTournament.RoleName;

                await StateManager.UpdateTournamentRole(existingTournament, existingTournament.Settings.Roles[existingRoleIndex]);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentRolePermissions)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_role_permissions)]
        [HttpPut]
        public async Task SetTournamentRolePermissions([FromBody] Request.SetTournamentRolePermissions updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingRoleIndex = existingTournament.Settings.Roles.FindIndex(x => x.Guid == updateTournament.RoleId || x.RoleId == updateTournament.RoleId);
                if (existingRoleIndex == -1)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Could not find role with that ID",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                if (!CanGrantPermissions(updateTournament.TournamentId, updateTournament.Permissions, user))
                {
                    await SendCannotGrantPermissions(user, existingTournament);
                    return;
                }

                existingTournament.Settings.Roles[existingRoleIndex].Permissions.Clear();
                existingTournament.Settings.Roles[existingRoleIndex].Permissions.AddRange(updateTournament.Permissions);

                await StateManager.UpdateTournamentRole(existingTournament, existingTournament.Settings.Roles[existingRoleIndex]);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.RemoveTournamentRole)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.remove_tournament_role)]
        [HttpPut]
        public async Task RemoveTournamentRole([FromBody] Request.RemoveTournamentRole updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingRole = existingTournament.Settings.Roles.FirstOrDefault(x => x.Guid == updateTournament.RoleId || x.RoleId == updateTournament.RoleId);
                if (existingRole == null)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Success,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Could not find role with that ID",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                existingTournament.Settings.Roles.RemoveAll(x => x.Guid == updateTournament.RoleId || x.RoleId == updateTournament.RoleId);

                await StateManager.RemoveTournamentRole(existingTournament, existingRole);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.AddTournamentTeam)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.add_tournament_team)]
        [HttpPost]
        public async Task AddTournamentTeam([FromBody] Request.AddTournamentTeam updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                updateTournament.Team.Guid = Guid.NewGuid().ToString();
                existingTournament.Settings.Teams.Add(updateTournament.Team);

                await StateManager.AddTournamentTeam(existingTournament, updateTournament.Team);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentTeamName)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_team_name)]
        [HttpPut]
        public async Task SetTournamentTeamName([FromBody] Request.SetTournamentTeamName updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingTeamIndex = existingTournament.Settings.Teams.FindIndex(x => x.Guid == updateTournament.TeamId);
                if (existingTeamIndex == -1)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Could not find team with that ID",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                existingTournament.Settings.Teams[existingTeamIndex].Name = updateTournament.TeamName;

                await StateManager.UpdateTournamentTeam(existingTournament, existingTournament.Settings.Teams[existingTeamIndex]);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentTeamImage)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_team_image)]
        [HttpPut]
        public async Task SetTournamentTeamImage([FromBody] Request.SetTournamentTeamImage updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingTeamIndex = existingTournament.Settings.Teams.FindIndex(x => x.Guid == updateTournament.TeamId);
                if (existingTeamIndex == -1)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Could not find team with that ID",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                existingTournament.Settings.Teams[existingTeamIndex].Image = updateTournament.TeamImage;

                await StateManager.UpdateTournamentTeam(existingTournament, existingTournament.Settings.Teams[existingTeamIndex]);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.RemoveTournamentTeam)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.remove_tournament_team)]
        [HttpPut]
        public async Task RemoveTournamentTeam([FromBody] Request.RemoveTournamentTeam updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingTeam = existingTournament.Settings.Teams.Find(x => x.Guid == updateTournament.TeamId);
                existingTournament.Settings.Teams.RemoveAll(x => x.Guid == updateTournament.TeamId);

                await StateManager.RemoveTournamentTeam(existingTournament, existingTeam);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.AddTournamentPool)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.add_tournament_pool)]
        [HttpPost]
        public async Task AddTournamentPool([FromBody] Request.AddTournamentPool updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                updateTournament.Pool.Guid = Guid.NewGuid().ToString();
                existingTournament.Settings.Pools.Add(updateTournament.Pool);

                await StateManager.AddTournamentPool(existingTournament, updateTournament.Pool);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentPoolName)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_pool_name)]
        [HttpPut]
        public async Task SetTournamentPoolName([FromBody] Request.SetTournamentPoolName updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingIndex = existingTournament.Settings.Pools.FindIndex(x => x.Guid == updateTournament.PoolId);
                if (existingIndex == -1)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Could not find pool with that ID",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                existingTournament.Settings.Pools[existingIndex].Name = updateTournament.PoolName;

                await StateManager.UpdateTournamentPool(existingTournament, existingTournament.Settings.Pools[existingIndex]);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.SetTournamentPoolImage)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.set_tournament_pool_image)]
        [HttpPut]
        public async Task SetTournamentPoolImage([FromBody] Request.SetTournamentPoolImage updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingIndex = existingTournament.Settings.Pools.FindIndex(x => x.Guid == updateTournament.PoolId);
                if (existingIndex == -1)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Could not find pool with that ID",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                existingTournament.Settings.Pools[existingIndex].Image = updateTournament.PoolImage;

                await StateManager.UpdateTournamentPool(existingTournament, existingTournament.Settings.Pools[existingIndex]);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.AddTournamentPoolMaps)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.add_tournament_pool_maps)]
        [HttpPost]
        public async Task AddTournamentPoolMaps([FromBody] Request.AddTournamentPoolMaps updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                // Moon's note 1/3/2026: Why are we updating the state here, then calling
                // a statemanager function to add the song? Why are they not the same thing?
                // ...Okay I kinda see it, based on the above examples. Kinda.
                // Other functions like UpdatePool don't necessarily know what part is being
                // updated, so they just accept the updated pool as the paramter. Sorta makes sense,
                // if confusing.
                var existingPool = existingTournament.Settings.Pools.FirstOrDefault(x => x.Guid == updateTournament.PoolId);
                existingPool.Maps.AddRange(updateTournament.Maps);

                await StateManager.AddTournamentPoolSongs(existingTournament, existingPool, updateTournament.Maps);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.UpdateTournamentPoolMaps)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.update_tournament_pool_map)]
        [HttpPut]
        public async Task UpdateTournamentPoolMap([FromBody] Request.UpdateTournamentPoolMap updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingPool = existingTournament.Settings.Pools.FirstOrDefault(x => x.Guid == updateTournament.PoolId);
                var existingMapIndex = existingPool.Maps.FindIndex(x => x.Guid == updateTournament.Map.Guid);
                if (existingMapIndex == -1)
                {
                    await TAServer.Send(Guid.Parse(user.Guid), new Packet
                    {
                        Response = new Response
                        {
                            Type = Packets.Response.ResponseType.Fail,
                            RespondingToPacketId = ExecutionContext.Packet.Id,
                            update_tournament = new Response.UpdateTournament
                            {
                                Message = "Could not find pool map with that ID",
                                Tournament = existingTournament
                            }
                        }
                    });
                    return;
                }

                existingPool.Maps[existingMapIndex] = updateTournament.Map;

                await StateManager.UpdateTournamentPoolSong(existingTournament, existingPool, updateTournament.Map);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.RemoveTournamentPoolMaps)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.remove_tournament_pool_map)]
        [HttpPut]
        public async Task RemoveTournamentPoolMap([FromBody] Request.RemoveTournamentPoolMap updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingPool = existingTournament.Settings.Pools.FirstOrDefault(x => x.Guid == updateTournament.PoolId);
                var existingMap = existingPool.Maps.First(x => x.Guid == updateTournament.MapId);
                existingPool.Maps.RemoveAll(x => x.Guid == updateTournament.MapId);

                await StateManager.RemoveTournamentPoolSong(existingTournament, existingMap);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.RemoveTournamentPools)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.remove_tournament_pool)]
        [HttpPut]
        public async Task RemoveTournamentPool([FromBody] Request.RemoveTournamentPool updateTournament, [FromUser] User user)
        {
            var existingTournament = StateManager.GetTournament(updateTournament.TournamentId);
            if (existingTournament != null)
            {
                var existingPool = existingTournament.Settings.Pools.FirstOrDefault(x => x.Guid == updateTournament.PoolId);
                existingTournament.Settings.Pools.RemoveAll(x => x.Guid == updateTournament.PoolId);

                await StateManager.RemoveTournamentPool(existingTournament, existingPool);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Successfully updated tournament",
                            Tournament = existingTournament
                        }
                    }
                });
            }
            else
            {
                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        update_tournament = new Response.UpdateTournament
                        {
                            Message = "Tournament does not exist"
                        }
                    }
                });
            }
        }

        [AllowFromWebsocket]
        [RequirePermission(PermissionValues.DeleteTournament)]
        [PacketHandler((int)Packets.Request.TypeOneofCase.delete_tournament)]
        [HttpPut]
        public async Task DeleteTournament([FromBody] Request.DeleteTournament deleteTournament, [FromUser] User user)
        {
            var tournament = await StateManager.DeleteTournament(deleteTournament.TournamentId);

            await TAServer.Send(Guid.Parse(user.Guid), new Packet
            {
                Response = new Response
                {
                    Type = Packets.Response.ResponseType.Success,
                    RespondingToPacketId = ExecutionContext.Packet.Id,
                    delete_tournament = new Response.DeleteTournament
                    {
                        Message = "Successfully deleted tournament",
                        Tournament = tournament
                    }
                }
            });
        }

        [AllowFromWebsocket]
        [PacketHandler((int)Packets.Request.TypeOneofCase.add_server)]
        [NonAction]
        public async Task AddServer([FromBody] Packet packet, [FromUser] User user)
        {
            var addServer = packet.Request.add_server;

            //To add a server to the master list, we'll need to be sure we can connect to it first. If not, we'll tell the requester why.
            var newConnection = new TAClient(addServer.Server.Address, addServer.Server.WebsocketPort);

            //If we've been provided with a token to use, use it
            if (!string.IsNullOrWhiteSpace(addServer.AuthToken))
            {
                newConnection.SetAuthToken(addServer.AuthToken);
            }

            newConnection.ConnectedToServer += async (response) =>
            {
                TAServer.AddServerConnection(newConnection);

                await StateManager.AddServer(addServer.Server);

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Success,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        add_server = new Response.AddServer
                        {
                            Message = $"Server added to the master list!",
                        },
                    }
                });
            };

            newConnection.AuthorizationRequestedFromServer += async (authRequest) =>
            {
                newConnection.Shutdown();

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        add_server = new Response.AddServer
                        {
                            Message = $"Could not connect to your server due to an authorization error. Try adding an auth token in your AddServerToList request",
                        },
                    }
                });
            };

            newConnection.FailedToConnectToServer += async (response) =>
            {
                newConnection.Shutdown();

                await TAServer.Send(Guid.Parse(user.Guid), new Packet
                {
                    Response = new Response
                    {
                        Type = Packets.Response.ResponseType.Fail,
                        RespondingToPacketId = ExecutionContext.Packet.Id,
                        add_server = new Response.AddServer
                        {
                            Message = $"Could not connect to your server. Try connecting directly to your server from TAUI to see if it's accessible from a regular/external setup",
                        },
                    }
                });
            };

            await newConnection.Connect();
        }
    }
}
