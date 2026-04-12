using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using MessangerWeb.Models;
using MessangerWeb.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Microsoft.Extensions.Configuration;
using MessangerWeb.Hubs;

namespace MessangerWeb.Controllers
{
    public class UserDashboardController : Controller
    {
        private readonly string connectionString;
        private readonly string fileUploadPath = "wwwroot/uploads/chatfiles/";
        private readonly IVideoCallHistoryService _videoCallHistoryService;
        private readonly ILogger<UserDashboardController> _logger;
        private readonly IVideoCallParticipantService _videoCallParticipantService;
        private readonly IHubContext<ChatHub> _chatHub;

        public UserDashboardController(
            IVideoCallHistoryService videoCallHistoryService,
            IVideoCallParticipantService videoCallParticipantService,
            ILogger<UserDashboardController> logger,
            IConfiguration configuration,
            IHubContext<ChatHub> chatHub)
        {
            _videoCallHistoryService = videoCallHistoryService;
            _videoCallParticipantService = videoCallParticipantService;
            _logger = logger;
            connectionString = configuration.GetConnectionString("DefaultConnection");
            _chatHub = chatHub;
        }

        public IActionResult Index(string selectedUserId = null, int? selectedGroupId = null)
        {
            var userType = HttpContext.Session.GetString("UserType");
            var userId = HttpContext.Session.GetString("UserId");
            var userEmail = HttpContext.Session.GetString("Email");

            if (userType != "User" || string.IsNullOrEmpty(userId))
            {
                TempData["ErrorMessage"] = "Please login to access the dashboard.";
                return RedirectToAction("UserLogin", "Account");
            }

            if (!IsUserActive(userId))
            {
                HttpContext.Session.Clear();
                TempData["ErrorMessage"] = "Your account has been deactivated.";
                return RedirectToAction("UserLogin", "Account");
            }

            var firstName = HttpContext.Session.GetString("FirstName");
            var lastName = HttpContext.Session.GetString("LastName");
            var currentUser = GetUserById(userId);

            var users = GetAllUsersWithLastMessage(userId, userEmail);
            var groups = GetUserGroups(userEmail);
            var combinedChats = GetUnifiedChatsInternal(userId, userEmail, selectedUserId, selectedGroupId?.ToString());

            var model = new UserDashboardViewModel
            {
                FullName = $"{firstName} {lastName}".Trim(),
                UserId = userId,
                UserEmail = userEmail,
                UserPhotoBase64 = currentUser?.PhotoBase64,
                Users = users,
                Groups = groups,
                CombinedChats = combinedChats,
                CurrentViewType = !string.IsNullOrEmpty(selectedUserId) ? "user" :
                                 selectedGroupId.HasValue ? "group" : null
            };

            if (!string.IsNullOrEmpty(selectedUserId))
            {
                model.SelectedUser = GetUserById(selectedUserId);
                if (model.SelectedUser != null)
                {
                    model.Messages = GetMessages(userEmail, model.SelectedUser.Email);
                    model.CurrentViewType = "user";
                    MarkMessagesAsRead(userEmail, model.SelectedUser.Email);

                    var userChat = combinedChats.FirstOrDefault(c =>
                        c.ChatType == "user" && c.ChatId == selectedUserId);
                    if (userChat != null)
                    {
                        userChat.UnreadCount = 0;
                        userChat.IsSelected = true;
                    }
                }
            }
            else if (selectedGroupId.HasValue)
            {
                model.SelectedGroup = model.Groups.FirstOrDefault(g => g.GroupId == selectedGroupId.Value);
                if (model.SelectedGroup != null)
                {
                    model.GroupMessages = GetGroupMessagesByGroupId(selectedGroupId.Value, userEmail);
                    model.CurrentViewType = "group";
                    MarkGroupMessagesAsReadForUser(userEmail, selectedGroupId.Value);

                    var groupChat = combinedChats.FirstOrDefault(c =>
                        c.ChatType == "group" && c.ChatId == selectedGroupId.Value.ToString());
                    if (groupChat != null)
                    {
                        groupChat.UnreadCount = 0;
                        groupChat.IsSelected = true;
                    }
                }
            }

            return View(model);
        }

        // ========================================
        // REAL-TIME BROADCASTING METHODS
        // ========================================

        private async Task BroadcastMessageSent(string senderId, string receiverId, string message, DateTime sentAt)
        {
            await _chatHub.Clients.Group($"user_{receiverId}").SendAsync("ReceiveMessage", new
            {
                senderId = senderId,
                message = message,
                sentAt = sentAt,
                isNewMessage = true,
                updateChatOrder = true
            });
        }

        private async Task BroadcastGroupMessageSent(int groupId, string senderId, string message, string senderName, DateTime sentAt)
        {
            await _chatHub.Clients.Group($"group_{groupId}").SendAsync("ReceiveGroupMessage", new
            {
                senderId = senderId,
                message = message,
                sentAt = sentAt,
                senderName = senderName,
                groupId = groupId,
                isNewMessage = true,
                updateChatOrder = true
            });
        }

        private async Task BroadcastProfileUpdate(string userId, string firstName, string lastName, string photoBase64)
        {
            await _chatHub.Clients.All.SendAsync("ProfileUpdated", new
            {
                userId = userId,
                firstName = firstName,
                lastName = lastName,
                fullName = $"{firstName} {lastName}",
                photoBase64 = photoBase64,
                updatedAt = DateTime.UtcNow
            });
        }

        private async Task BroadcastGroupUpdate(int groupId, string groupName, string groupImageBase64)
        {
            await _chatHub.Clients.Group($"group_{groupId}").SendAsync("GroupUpdated", new
            {
                groupId = groupId,
                groupName = groupName,
                groupImageBase64 = groupImageBase64,
                updatedAt = DateTime.UtcNow
            });
        }

        private async Task UpdateChatListForUser(string userId)
        {
            await _chatHub.Clients.Group($"chatlist_{userId}").SendAsync("UpdateChatList");
        }

        private async Task UpdateUnreadCounts(string userId)
        {
            await _chatHub.Clients.Group($"chatlist_{userId}").SendAsync("UpdateUnreadCounts");
        }

        private async Task UpdateChatOrderAfterMessage(string currentUserId, string currentUserEmail,
            string receiverId = null, int? groupId = null)
        {
            try
            {
                var users = GetAllUsersWithLastMessage(currentUserId, currentUserEmail);
                var groups = GetUserGroups(currentUserEmail);
                var updatedChats = BuildCombinedChats(users, groups);

                await _chatHub.Clients.Group($"chatlist_{currentUserId}").SendAsync("UpdateChatList", updatedChats);

                if (groupId.HasValue)
                {
                    var groupMembers = await GetGroupMemberIdsAsync(groupId.Value);
                    foreach (var memberId in groupMembers)
                    {
                        if (memberId != currentUserId)
                        {
                            await _chatHub.Clients.Group($"chatlist_{memberId}").SendAsync("UpdateChatList");
                        }
                    }
                }
                else if (!string.IsNullOrEmpty(receiverId))
                {
                    await _chatHub.Clients.Group($"chatlist_{receiverId}").SendAsync("UpdateChatList");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error updating chat order: {ex.Message}");
            }
        }

        // ========================================
        // COMBINED CHAT BUILDER
        // ========================================

        private List<CombinedChatEntry> BuildCombinedChats(
            List<UserInfo> users,
            List<GroupInfo> groups,
            string selectedUserId = null,
            string selectedGroupId = null)
        {
            var combinedChats = new List<CombinedChatEntry>();

            foreach (var user in users)
            {
                combinedChats.Add(new CombinedChatEntry
                {
                    ChatType = "user",
                    ChatId = user.UserId,
                    ChatName = user.FullName,
                    PhotoBase64 = user.PhotoBase64,
                    LastTime = user.LastMessageTime,
                    LastMessageTime = user.LastMessageTime,
                    UnreadCount = user.UnreadCount,
                    IsSelected = selectedUserId == user.UserId
                });
            }

            foreach (var group in groups)
            {
                combinedChats.Add(new CombinedChatEntry
                {
                    ChatType = "group",
                    ChatId = group.GroupId.ToString(),
                    ChatName = group.GroupName,
                    PhotoBase64 = group.GroupImageBase64,
                    LastTime = group.LastMessageTime,
                    LastMessageTime = group.LastMessageTime,
                    UnreadCount = group.UnreadCount,
                    IsSelected = selectedGroupId == group.GroupId.ToString()
                });
            }

            // FIX: Sort by LastTime descending � users and groups interleaved by most recent activity
            return combinedChats
                .OrderByDescending(c => c.LastTime)
                .ThenByDescending(c => c.UnreadCount > 0)
                .ThenBy(c => c.ChatName)
                .ToList();
        }

        private void UpdateCombinedChatsAfterSelection(List<CombinedChatEntry> combinedChats,
            string chatType, string chatId)
        {
            var chat = combinedChats.FirstOrDefault(c =>
                c.ChatType == chatType && c.ChatId == chatId);

            if (chat != null)
            {
                chat.UnreadCount = 0;
                chat.IsSelected = true;
                chat.LastTime = DateTime.UtcNow;

                combinedChats.Sort((a, b) =>
                {
                    var timeCompare = b.LastTime.CompareTo(a.LastTime);
                    if (timeCompare != 0) return timeCompare;
                    return b.UnreadCount.CompareTo(a.UnreadCount);
                });
            }
        }

        // ========================================
        // CHAT LIST ENDPOINTS
        // ========================================

        [HttpPost]
        public async Task<IActionResult> MarkChatAsRead(string chatType, string chatId)
        {
            try
            {
                var userEmail = HttpContext.Session.GetString("Email");
                var userId = HttpContext.Session.GetString("UserId");

                if (string.IsNullOrEmpty(userEmail))
                    return Json(new { success = false, message = "User not logged in" });

                bool result = false;

                if (chatType == "user")
                {
                    var user = GetUserById(chatId);
                    if (user != null)
                        result = MarkMessagesAsRead(userEmail, user.Email);
                }
                else if (chatType == "group")
                {
                    if (int.TryParse(chatId, out int groupId))
                        result = MarkGroupMessagesAsReadForUser(userEmail, groupId);
                }

                if (result)
                {
                    var users = GetAllUsersWithLastMessage(userId, userEmail);
                    var groups = GetUserGroups(userEmail);
                    var updatedChats = BuildCombinedChats(users, groups);

                    await _chatHub.Clients.Group($"chatlist_{userId}").SendAsync("UpdateChatList", updatedChats);

                    return Json(new { success = true, chats = updatedChats });
                }

                return Json(new { success = false, message = "Failed to mark messages as read" });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error marking chat as read: {ex.Message}");
                return Json(new { success = false, message = ex.Message });
            }
        }

        // FIX: GetUpdatedChatList now uses controller's own BuildCombinedChats
        // instead of a separate ChatService, ensuring consistent sort order
        [HttpGet]
        public IActionResult GetUpdatedChatList()
        {
            try
            {
                var userId = HttpContext.Session.GetString("UserId");
                var userEmail = HttpContext.Session.GetString("Email");

                if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(userEmail))
                    return Json(new { success = false, message = "User not authenticated" });

                var users = GetAllUsersWithLastMessage(userId, userEmail);
                var groups = GetUserGroups(userEmail);

                // Use controller's own BuildCombinedChats � same sort logic as Index()
                var chats = BuildCombinedChats(users, groups);

                return Json(new
                {
                    success = true,
                    chats = chats,
                    timestamp = DateTime.UtcNow.ToString("o")
                });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public IActionResult RefreshChatList()
        {
            var userId = HttpContext.Session.GetString("UserId");
            var userEmail = HttpContext.Session.GetString("Email");

            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not authenticated" });

            try
            {
                var combinedChats = GetUnifiedChatsInternal(userId, userEmail, null, null);

                return Json(new
                {
                    success = true,
                    chats = combinedChats,
                    timestamp = DateTime.UtcNow.ToString("o")
                });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        // ========================================
        // MESSAGE ENDPOINTS
        // ========================================

        [HttpPost]
        public async Task<IActionResult> SendMessage(string receiverId, string messageText)
        {
            var senderId = HttpContext.Session.GetString("UserId");
            var senderEmail = HttpContext.Session.GetString("Email");

            if (string.IsNullOrEmpty(senderId))
                return Json(new { success = false, message = "Session expired. Please login again." });

            try
            {
                var receiverUser = GetUserById(receiverId);
                if (receiverUser == null)
                    return Json(new { success = false, message = "Receiver not found" });

                var utcNow = DateTime.UtcNow;
                long newMessageId = 0;  // ← capture the inserted ID

                using (var connection = new MySqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    var query = @"INSERT INTO messages (sender_email, receiver_email, message, sent_at, is_read) 
                         VALUES (@SenderEmail, @ReceiverEmail, @Message, @SentAt, 0);
                         SELECT LAST_INSERT_ID();";  // ← get the ID

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@SenderEmail", senderEmail);
                        command.Parameters.AddWithValue("@ReceiverEmail", receiverUser.Email);
                        command.Parameters.AddWithValue("@Message", messageText);
                        command.Parameters.AddWithValue("@SentAt", utcNow);
                        newMessageId = Convert.ToInt64(await command.ExecuteScalarAsync());  // ← get ID
                    }
                }

                var messageData = new  // ← shared object for both sender and receiver
                {
                    messageId = newMessageId,
                    senderId = senderId,
                    receiverId = receiverId,       // ← CRITICAL FIX: include receiverId so sender's UI can identify its own chat
                    message = messageText,
                    sentAt = utcNow,
                    isNewMessage = true,
                    updateChatOrder = true
                };

                // Broadcast to receiver
                await _chatHub.Clients.Group($"user_{receiverId}").SendAsync("ReceiveMessage", messageData);
                // Broadcast to sender (so their own screen updates)
                await _chatHub.Clients.Group($"user_{senderId}").SendAsync("ReceiveMessage", messageData);

                await UpdateChatListForUser(senderId);
                await UpdateChatListForUser(receiverId);
                await UpdateUnreadCounts(receiverId);

                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public async Task<IActionResult> SendFile(IFormFile file, string receiverId)
        {
            var senderId = HttpContext.Session.GetString("UserId");
            var senderEmail = HttpContext.Session.GetString("Email");

            if (string.IsNullOrEmpty(senderId))
                return Json(new { success = false, message = "Session expired. Please login again." });

            if (string.IsNullOrEmpty(receiverId))
                return Json(new { success = false, message = "Invalid receiver ID." });

            if (file == null || file.Length == 0)
                return Json(new { success = false, message = "Invalid file data." });

            try
            {
                var receiverUser = GetUserById(receiverId);
                if (receiverUser == null)
                    return Json(new { success = false, message = "Receiver not found" });

                if (!Directory.Exists(fileUploadPath))
                    Directory.CreateDirectory(fileUploadPath);

                var fileName = Guid.NewGuid().ToString() + Path.GetExtension(file.FileName);
                var filePath = Path.Combine(fileUploadPath, fileName);
                var relativePath = $"/uploads/chatfiles/{fileName}";

                using (var stream = new FileStream(filePath, FileMode.Create))
                {
                    file.CopyTo(stream);
                }

                var imageExtensions = new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp" };
                var isImage = imageExtensions.Contains(Path.GetExtension(file.FileName).ToLower());

                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    string query;

                    if (isImage)
                    {
                        query = @"INSERT INTO messages (sender_email, receiver_email, message, sent_at, is_read, image_path, file_name, file_original_name) 
                                 VALUES (@SenderEmail, @ReceiverEmail, '', NOW(), 0, @ImagePath, @FileName, @FileOriginalName)";
                    }
                    else
                    {
                        query = @"INSERT INTO messages (sender_email, receiver_email, message, sent_at, is_read, file_path, file_name, file_original_name) 
                                 VALUES (@SenderEmail, @ReceiverEmail, '', NOW(), 0, @FilePath, @FileName, @FileOriginalName)";
                    }

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@SenderEmail", senderEmail);
                        command.Parameters.AddWithValue("@ReceiverEmail", receiverUser.Email);
                        command.Parameters.AddWithValue("@FilePath", (object)(isImage ? null : relativePath) ?? DBNull.Value);
                        command.Parameters.AddWithValue("@ImagePath", (object)(isImage ? relativePath : null) ?? DBNull.Value);
                        command.Parameters.AddWithValue("@FileName", fileName);
                        command.Parameters.AddWithValue("@FileOriginalName", file.FileName);
                        command.ExecuteNonQuery();
                    }
                }

                var messageData = new
                {
                    senderId = senderId,
                    receiverId = receiverId,       // ← CRITICAL FIX: include receiverId for sender's UI
                    message = "",
                    sentAt = DateTime.UtcNow,
                    filePath = isImage ? null : relativePath,
                    imagePath = isImage ? relativePath : null,
                    fileName = file.FileName,
                    fileOriginalName = file.FileName,
                };

                await _chatHub.Clients.Group($"user_{receiverId}").SendAsync("ReceiveMessage", messageData);
                await _chatHub.Clients.Group($"user_{senderId}").SendAsync("ReceiveMessage", messageData);

                return Json(new { success = true, fileName = file.FileName, isImage = isImage });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public IActionResult GetMessages(string otherUserId)
        {
            var currentUserId = HttpContext.Session.GetString("UserId");
            var currentUserEmail = HttpContext.Session.GetString("Email");

            if (string.IsNullOrEmpty(currentUserId) || string.IsNullOrEmpty(otherUserId))
                return Json(new { success = false, message = "Invalid user data" });

            var otherUser = GetUserById(otherUserId);
            if (otherUser == null)
                return Json(new { success = false, message = "User not found" });

            var messages = GetMessages(currentUserEmail, otherUser.Email);
            return Json(new { success = true, messages = messages });
        }

        [HttpGet]
        public IActionResult GetGroupMessages(int groupId)
        {
            var userEmail = HttpContext.Session.GetString("Email");

            Console.WriteLine($"[GetGroupMessages] groupId={groupId}, email={userEmail}");

            if (string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not logged in" });

            try
            {
                // Check if user is member of this group
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    // Verify group exists
                    using (var cmd = new MySqlCommand(
                        "SELECT COUNT(*) FROM `groups` WHERE group_id = @GroupId",
                        connection))
                    {
                        cmd.Parameters.AddWithValue("@GroupId", groupId);
                        var groupExists = Convert.ToInt32(cmd.ExecuteScalar());
                        Console.WriteLine($"[GetGroupMessages] Group exists: {groupExists}");
                    }

                    // Verify user is member
                    using (var cmd = new MySqlCommand(
                        "SELECT COUNT(*) FROM group_members WHERE group_id = @GroupId AND student_email = @Email",
                        connection))
                    {
                        cmd.Parameters.AddWithValue("@GroupId", groupId);
                        cmd.Parameters.AddWithValue("@Email", userEmail);
                        var isMember = Convert.ToInt32(cmd.ExecuteScalar());
                        Console.WriteLine($"[GetGroupMessages] Is member: {isMember}");
                    }

                    // Count messages
                    using (var cmd = new MySqlCommand(
                        "SELECT COUNT(*) FROM group_messages WHERE group_id = @GroupId",
                        connection))
                    {
                        cmd.Parameters.AddWithValue("@GroupId", groupId);
                        var msgCount = Convert.ToInt32(cmd.ExecuteScalar());
                        Console.WriteLine($"[GetGroupMessages] Message count in DB: {msgCount}");
                    }
                }

                var messages = GetGroupMessagesByGroupId(groupId, userEmail);
                Console.WriteLine($"[GetGroupMessages] Returning {messages.Count} messages");

                return Json(new { success = true, messages = messages });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GetGroupMessages] EXCEPTION: {ex.Message}");
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public async Task<IActionResult> SendGroupMessage(int groupId, string messageText)
        {
            var senderEmail = HttpContext.Session.GetString("Email");
            var senderId = HttpContext.Session.GetString("UserId");
            var userName = HttpContext.Session.GetString("FirstName") + " " + HttpContext.Session.GetString("LastName");

            if (string.IsNullOrEmpty(senderEmail))
                return Json(new { success = false, message = "Session expired." });

            try
            {
                var utcNow = DateTime.UtcNow;
                long newMessageId = 0;

                using (var connection = new MySqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    var query = @"INSERT INTO group_messages (group_id, sender_email, message, sent_at, is_read) 
                         VALUES (@GroupId, @SenderEmail, @Message, @SentAt, 0);
                         UPDATE `groups` SET last_activity = @SentAt WHERE group_id = @GroupId;
                         SELECT LAST_INSERT_ID();";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        command.Parameters.AddWithValue("@SenderEmail", senderEmail);
                        command.Parameters.AddWithValue("@Message", messageText);
                        command.Parameters.AddWithValue("@SentAt", utcNow);
                        newMessageId = Convert.ToInt64(await command.ExecuteScalarAsync());
                    }
                }

                var messageData = new
                {
                    messageId = newMessageId,
                    senderId = senderId,           // ← userId string (not email)
                    senderEmail = senderEmail,
                    message = messageText,
                    sentAt = utcNow,
                    senderName = userName,
                    groupId = groupId,
                    isNewMessage = true,
                    updateChatOrder = true
                };

                // This broadcasts to ALL group members including sender
                await _chatHub.Clients.Group($"group_{groupId}").SendAsync("ReceiveGroupMessage", messageData);

                var groupMembers = await GetGroupMemberIdsAsync(groupId);
                foreach (var memberId in groupMembers)
                {
                    if (memberId != senderId)
                        await _chatHub.Clients.Group($"chatlist_{memberId}").SendAsync("UpdateChatList");
                }

                await _chatHub.Clients.Group($"chatlist_{senderId}").SendAsync("UpdateChatList");

                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public async Task<IActionResult> SendGroupFile(IFormFile file, int groupId)
        {
            var senderEmail = HttpContext.Session.GetString("Email");
            var senderId = HttpContext.Session.GetString("UserId");
            var userName = HttpContext.Session.GetString("FirstName") + " " + HttpContext.Session.GetString("LastName");

            if (string.IsNullOrEmpty(senderEmail))
                return Json(new { success = false, message = "Session expired. Please login again." });

            if (groupId <= 0)
                return Json(new { success = false, message = "Invalid group ID." });

            if (file == null || file.Length == 0)
                return Json(new { success = false, message = "Invalid file data." });

            try
            {
                if (!Directory.Exists(fileUploadPath))
                    Directory.CreateDirectory(fileUploadPath);

                var fileName = Guid.NewGuid().ToString() + Path.GetExtension(file.FileName);
                var filePath = Path.Combine(fileUploadPath, fileName);
                var relativePath = $"/uploads/chatfiles/{fileName}";

                using (var stream = new FileStream(filePath, FileMode.Create))
                {
                    file.CopyTo(stream);
                }

                var imageExtensions = new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp" };
                var isImage = imageExtensions.Contains(Path.GetExtension(file.FileName).ToLower());

                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    string query = @"INSERT INTO group_messages (group_id, sender_email, message, sent_at, is_read, file_path, file_original_name) 
                                    VALUES (@GroupId, @SenderEmail, '', NOW(), 0, @FilePath, @FileOriginalName);
                                    UPDATE `groups` SET last_activity = NOW() WHERE group_id = @GroupId;";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        command.Parameters.AddWithValue("@SenderEmail", senderEmail);
                        command.Parameters.AddWithValue("@FilePath", relativePath);
                        command.Parameters.AddWithValue("@FileOriginalName", file.FileName);
                        command.ExecuteNonQuery();
                    }
                }

                var messageData = new
                {
                    senderId = senderId,
                    message = "",
                    sentAt = DateTime.UtcNow,
                    senderName = userName,
                    filePath = relativePath,
                    fileOriginalName = file.FileName,
                    groupId = groupId,
                    isImage = isImage
                };

                await _chatHub.Clients.Group($"group_{groupId}").SendAsync("ReceiveGroupMessage", messageData);

                return Json(new { success = true, fileName = file.FileName, isImage = isImage });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        // ========================================
        // MARK AS READ ENDPOINTS
        // ========================================

        [HttpPost]
        public IActionResult MarkMessagesAsRead(string otherUserId)
        {
            try
            {
                var userEmail = HttpContext.Session.GetString("Email");
                if (string.IsNullOrEmpty(userEmail))
                    return Json(new { success = false });

                var otherUser = GetUserById(otherUserId);
                if (otherUser == null)
                    return Json(new { success = false });

                var result = MarkMessagesAsRead(userEmail, otherUser.Email);
                return Json(new { success = result });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error marking messages as read: {ex.Message}");
                return Json(new { success = false });
            }
        }

        [HttpPost]
        public async Task<IActionResult> MarkGroupMessagesAsRead(int groupId)
        {
            try
            {
                var userEmail = HttpContext.Session.GetString("Email");
                var userId = HttpContext.Session.GetString("UserId");

                if (string.IsNullOrEmpty(userEmail))
                    return Json(new { success = false });

                var result = MarkGroupMessagesAsReadForUser(userEmail, groupId);

                if (result)
                {
                    var users = GetAllUsersWithLastMessage(userId, userEmail);
                    var groups = GetUserGroups(userEmail);
                    var combinedChats = BuildCombinedChats(users, groups);

                    await _chatHub.Clients.Group($"chatlist_{userId}").SendAsync("UpdateChatList");

                    return Json(new
                    {
                        success = true,
                        chats = combinedChats,
                        unreadMessages = GetUnreadMessagesCount(userEmail)
                    });
                }

                return Json(new { success = false });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error marking group messages as read: {ex.Message}");
                return Json(new { success = false });
            }
        }

        [HttpPost]
        public IActionResult MarkMessagesAsReadByUserId(string otherUserId)
        {
            var currentUserEmail = HttpContext.Session.GetString("Email");
            if (string.IsNullOrEmpty(currentUserEmail) || string.IsNullOrEmpty(otherUserId))
                return Json(new { success = false, message = "Invalid request" });

            try
            {
                string otherUserEmail = null;
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    var userQuery = "SELECT email FROM students WHERE id = @UserId";
                    using (var command = new MySqlCommand(userQuery, connection))
                    {
                        command.Parameters.AddWithValue("@UserId", int.Parse(otherUserId));
                        var result = command.ExecuteScalar();
                        if (result != null)
                            otherUserEmail = result.ToString();
                    }
                }

                if (string.IsNullOrEmpty(otherUserEmail))
                    return Json(new { success = false, message = "User not found" });

                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    var query = @"UPDATE messages 
                                 SET is_read = 1 
                                 WHERE receiver_email = @CurrentUserEmail 
                                 AND sender_email = @OtherUserEmail 
                                 AND is_read = 0";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@CurrentUserEmail", currentUserEmail);
                        command.Parameters.AddWithValue("@OtherUserEmail", otherUserEmail);
                        command.ExecuteNonQuery();
                    }
                }

                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error marking messages as read: {ex.Message}");
                return Json(new { success = false, message = ex.Message });
            }
        }

        // ========================================
        // UNREAD COUNTS
        // ========================================

        [HttpGet]
        public IActionResult GetUnreadCounts()
        {
            try
            {
                var userEmail = HttpContext.Session.GetString("Email");
                if (string.IsNullOrEmpty(userEmail))
                    return Json(new { success = false, unreadCounts = new List<object>() });

                var unreadDict = GetUnreadMessagesCount(userEmail);

                var unreadList = new List<object>();
                foreach (var kvp in unreadDict)
                {
                    string chatType = kvp.Key.StartsWith("user_") ? "user" : "group";
                    string chatId = kvp.Key.Replace("user_", "").Replace("group_", "");

                    unreadList.Add(new
                    {
                        type = chatType,
                        id = chatId,
                        count = kvp.Value
                    });
                }

                return Json(new { success = true, unreadCounts = unreadList });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error getting unread counts: {ex.Message}");
                return Json(new { success = false, unreadCounts = new List<object>() });
            }
        }

        // ========================================
        // PROFILE MANAGEMENT
        // ========================================

        [HttpGet]
        public IActionResult GetCurrentUserProfile()
        {
            var userId = HttpContext.Session.GetString("UserId");
            if (string.IsNullOrEmpty(userId))
                return Json(new { success = false, message = "User not logged in" });

            try
            {
                var user = GetUserById(userId);
                if (user != null)
                {
                    return Json(new
                    {
                        success = true,
                        userId = user.UserId,
                        firstName = user.FirstName,
                        lastName = user.LastName,
                        photoBase64 = user.PhotoBase64
                    });
                }
                return Json(new { success = false, message = "User not found" });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpPost]
        public async Task<IActionResult> UpdateProfile(ProfileUpdateModel model)
        {
            var userId = HttpContext.Session.GetString("UserId");
            if (string.IsNullOrEmpty(userId) || userId != model.UserId)
                return Json(new { success = false, message = "Unauthorized" });

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    string query;
                    MySqlCommand command;
                    string photoBase64 = null;

                    if (model.ProfileImage != null && model.ProfileImage.Length > 0)
                    {
                        using (var memoryStream = new MemoryStream())
                        {
                            model.ProfileImage.CopyTo(memoryStream);
                            var photoData = memoryStream.ToArray();
                            photoBase64 = Convert.ToBase64String(photoData);

                            query = "UPDATE students SET firstname = @FirstName, lastname = @LastName, photo = @Photo WHERE id = @UserId";
                            command = new MySqlCommand(query, connection);
                            command.Parameters.AddWithValue("@FirstName", model.FirstName);
                            command.Parameters.AddWithValue("@LastName", model.LastName);
                            command.Parameters.AddWithValue("@Photo", photoData);
                            command.Parameters.AddWithValue("@UserId", int.Parse(model.UserId));
                        }
                    }
                    else
                    {
                        query = "UPDATE students SET firstname = @FirstName, lastname = @LastName WHERE id = @UserId";
                        command = new MySqlCommand(query, connection);
                        command.Parameters.AddWithValue("@FirstName", model.FirstName);
                        command.Parameters.AddWithValue("@LastName", model.LastName);
                        command.Parameters.AddWithValue("@UserId", int.Parse(model.UserId));
                    }

                    int rowsAffected = command.ExecuteNonQuery();

                    if (rowsAffected > 0)
                    {
                        HttpContext.Session.SetString("FirstName", model.FirstName);
                        HttpContext.Session.SetString("LastName", model.LastName);

                        await BroadcastProfileUpdate(userId, model.FirstName, model.LastName, photoBase64);

                        return Json(new { success = true, message = "Profile updated successfully", photoBase64 = photoBase64 });
                    }
                    else
                    {
                        return Json(new { success = false, message = "Failed to update profile" });
                    }
                }
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        // ========================================
        // GROUP MANAGEMENT
        // ========================================

        [HttpGet]
        public IActionResult GetGroups()
        {
            var userEmail = HttpContext.Session.GetString("Email");
            if (string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not logged in" });

            try
            {
                var groups = GetUserGroups(userEmail);
                return Json(new { success = true, groups = groups });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        [HttpGet]
        public IActionResult DebugGroups2()
        {
            var userEmail = HttpContext.Session.GetString("Email");

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    // Test 1: Does group_members have this user?
                    var memberCheck = new List<object>();
                    using (var cmd = new MySqlCommand(
                        "SELECT gm.group_id, g.group_name, gm.student_email FROM group_members gm JOIN `groups` g ON gm.group_id = g.group_id WHERE gm.student_email = @Email",
                        connection))
                    {
                        cmd.Parameters.AddWithValue("@Email", userEmail);
                        using (var r = cmd.ExecuteReader())
                            while (r.Read())
                                memberCheck.Add(new { groupId = r["group_id"].ToString(), groupName = r["group_name"].ToString(), email = r["student_email"].ToString() });
                    }

                    // Test 2: Does group_message_read_status table exist?
                    bool tableExists = false;
                    using (var cmd = new MySqlCommand(
                        "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'group_message_read_status'",
                        connection))
                    {
                        tableExists = Convert.ToInt32(cmd.ExecuteScalar()) > 0;
                    }

                    // Test 3: Run GetUserGroups and catch any exception
                    List<GroupInfo> groups = new List<GroupInfo>();
                    string groupError = null;
                    try { groups = GetUserGroups(userEmail); }
                    catch (Exception ex) { groupError = ex.Message + " | " + ex.StackTrace; }

                    return Json(new
                    {
                        sessionEmail = userEmail,
                        memberCheck,
                        tableExists,
                        groupsCount = groups.Count,
                        groups = groups.Select(g => new { g.GroupId, g.GroupName }),
                        groupError
                    });
                }
            }
            catch (Exception ex)
            {
                return Json(new { error = ex.Message });
            }
        }

        [HttpGet]
        public IActionResult DebugGroups()
        {
            var userEmail = HttpContext.Session.GetString("Email");
            var userId = HttpContext.Session.GetString("UserId");

            var result = new List<object>();

            using (var connection = new MySqlConnection(connectionString))
            {
                connection.Open();

                // Check what groups exist
                var allGroups = new List<object>();
                using (var cmd = new MySqlCommand("SELECT group_id, group_name, created_by, last_activity FROM `groups` ORDER BY group_id DESC LIMIT 10", connection))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                        allGroups.Add(new
                        {
                            groupId = reader["group_id"],
                            groupName = reader["group_name"],
                            createdBy = reader["created_by"],
                            lastActivity = reader["last_activity"]
                        });
                }

                // Check group_members for this user
                var myMemberships = new List<object>();
                using (var cmd = new MySqlCommand(
                    "SELECT gm.group_id, g.group_name, gm.student_email FROM group_members gm JOIN `groups` g ON gm.group_id = g.group_id WHERE gm.student_email = @Email",
                    connection))
                {
                    cmd.Parameters.AddWithValue("@Email", userEmail);
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                            myMemberships.Add(new
                            {
                                groupId = reader["group_id"],
                                groupName = reader["group_name"],
                                email = reader["student_email"]
                            });
                    }
                }

                // Check what GetUserGroups returns
                var groups = GetUserGroups(userEmail);

                return Json(new
                {
                    success = true,
                    sessionEmail = userEmail,
                    sessionUserId = userId,
                    allGroupsInDb = allGroups,
                    myMembershipsInDb = myMemberships,
                    groupsReturnedByMethod = groups.Select(g => new { g.GroupId, g.GroupName, g.UnreadCount, g.LastMessageTime })
                });
            }
        }

        [HttpPost]
        public async Task<IActionResult> CreateGroup([FromForm] CreateGroupModel model)
        {
            var userEmail = HttpContext.Session.GetString("Email");
            var userName = HttpContext.Session.GetString("FirstName") + " " + HttpContext.Session.GetString("LastName");

            if (string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not logged in" });

            if (string.IsNullOrEmpty(model.GroupName) || model.SelectedMembers == null || !model.SelectedMembers.Any())
                return Json(new { success = false, message = "Group name and at least one member are required" });

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    var groupQuery = @"INSERT INTO `groups` (`group_name`, `created_by`, `created_at`, `group_image`, `updated_at`, `last_activity`) 
                                     VALUES (@GroupName, @CreatedBy, NOW(), @GroupImage, NOW(), NOW());
                                     SELECT LAST_INSERT_ID();";

                    int groupId;
                    using (var command = new MySqlCommand(groupQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupName", model.GroupName);
                        command.Parameters.AddWithValue("@CreatedBy", userEmail);

                        if (model.GroupImage != null && model.GroupImage.Length > 0)
                        {
                            using (var memoryStream = new MemoryStream())
                            {
                                model.GroupImage.CopyTo(memoryStream);
                                command.Parameters.AddWithValue("@GroupImage", memoryStream.ToArray());
                            }
                        }
                        else
                        {
                            command.Parameters.AddWithValue("@GroupImage", DBNull.Value);
                        }

                        groupId = Convert.ToInt32(command.ExecuteScalar());
                    }

                    var memberQuery = @"INSERT INTO `group_members` (`group_id`, `student_email`, `joined_at`) 
                                      VALUES (@GroupId, @StudentEmail, NOW())";

                    using (var command = new MySqlCommand(memberQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        command.Parameters.AddWithValue("@StudentEmail", userEmail);
                        command.ExecuteNonQuery();
                    }

                    foreach (var memberEmail in model.SelectedMembers)
                    {
                        using (var command = new MySqlCommand(memberQuery, connection))
                        {
                            command.Parameters.AddWithValue("@GroupId", groupId);
                            command.Parameters.AddWithValue("@StudentEmail", memberEmail);
                            command.ExecuteNonQuery();
                        }
                    }

                    var messageQuery = @"INSERT INTO `group_messages` (`group_id`, `sender_email`, `message`, `sent_at`, `is_read`) 
                                       VALUES (@GroupId, @SenderEmail, @Message, NOW(), 1)";

                    using (var command = new MySqlCommand(messageQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        command.Parameters.AddWithValue("@SenderEmail", userEmail);
                        command.Parameters.AddWithValue("@Message", $"{userName} created group '{model.GroupName}'");
                        command.ExecuteNonQuery();
                    }

                    var memberIds = new List<string>();
                    var currentUserId = HttpContext.Session.GetString("UserId");

                    if (!string.IsNullOrEmpty(currentUserId))
                        memberIds.Add(currentUserId);

                    var getMemberIdsQuery = @"SELECT s.id FROM students s WHERE s.email IN (" +
                        string.Join(",", model.SelectedMembers.Select((s, i) => $"@Member{i}")) + ")";

                    using (var memberCmd = new MySqlCommand(getMemberIdsQuery, connection))
                    {
                        for (int i = 0; i < model.SelectedMembers.Count; i++)
                            memberCmd.Parameters.AddWithValue($"@Member{i}", model.SelectedMembers[i]);

                        using (var reader = memberCmd.ExecuteReader())
                        {
                            while (reader.Read())
                                memberIds.Add(reader["id"].ToString());
                        }
                    }

                    foreach (var mId in memberIds.Distinct())
                        await _chatHub.Clients.Group($"chatlist_{mId}").SendAsync("UpdateChatList");

                    return Json(new { success = true, message = "Group created successfully", groupId = groupId });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error creating group: {ex.Message}");
                return Json(new { success = false, message = $"Error: {ex.Message}" });
            }
        }

        [HttpGet]
        public IActionResult GetGroupMembers(int groupId)
        {
            var userEmail = HttpContext.Session.GetString("Email");
            if (string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not logged in" });

            try
            {
                var members = new List<object>();
                string groupCreator = "";

                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    var creatorQuery = "SELECT created_by FROM `groups` WHERE group_id = @GroupId";
                    using (var command = new MySqlCommand(creatorQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        var result = command.ExecuteScalar();
                        if (result != null)
                            groupCreator = result.ToString();
                    }

                    var query = @"SELECT s.id, s.firstname, s.lastname, s.email, s.photo, gm.joined_at
                                 FROM group_members gm
                                 INNER JOIN students s ON gm.student_email = s.email
                                 WHERE gm.group_id = @GroupId
                                 ORDER BY gm.joined_at ASC";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);

                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string memberEmail = reader["email"].ToString();
                                byte[] photoData = null;
                                if (reader["photo"] != DBNull.Value)
                                    photoData = (byte[])reader["photo"];

                                string photoBase64 = photoData != null ? Convert.ToBase64String(photoData) : null;

                                members.Add(new
                                {
                                    userId = reader["id"].ToString(),
                                    firstName = reader["firstname"].ToString(),
                                    lastName = reader["lastname"].ToString(),
                                    fullName = $"{reader["firstname"]} {reader["lastname"]}",
                                    email = memberEmail,
                                    photoBase64 = photoBase64,
                                    canRemove = userEmail == groupCreator && memberEmail != groupCreator
                                });
                            }
                        }
                    }
                }

                return Json(new { success = true, members = members });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error getting group members: {ex.Message}");
                return Json(new { success = false, message = "Error loading group members" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> RemoveMemberFromGroup(int groupId, string memberEmail)
        {
            var userEmail = HttpContext.Session.GetString("Email");
            if (string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not logged in" });

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    var checkQuery = "SELECT created_by FROM `groups` WHERE group_id = @GroupId";
                    using (var command = new MySqlCommand(checkQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        var createdBy = command.ExecuteScalar()?.ToString();

                        if (createdBy != userEmail)
                            return Json(new { success = false, message = "Only group creator can remove members" });
                    }

                    var deleteQuery = @"DELETE FROM group_members 
                                       WHERE group_id = @GroupId 
                                       AND student_email = @MemberEmail 
                                       AND student_email != (SELECT created_by FROM `groups` WHERE group_id = @GroupId)";

                    using (var command = new MySqlCommand(deleteQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        command.Parameters.AddWithValue("@MemberEmail", memberEmail);

                        int rowsAffected = command.ExecuteNonQuery();

                        if (rowsAffected > 0)
                        {
                            await _chatHub.Clients.Group($"group_{groupId}").SendAsync("GroupMemberRemoved",
                                new { groupId, memberEmail });

                            return Json(new { success = true, message = "Member removed successfully" });
                        }
                        else
                        {
                            return Json(new { success = false, message = "Failed to remove member or cannot remove group creator" });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error removing member: {ex.Message}");
                return Json(new { success = false, message = "Error removing member from group" });
            }
        }

        [HttpGet]
        public IActionResult GetAvailableMembers(int groupId)
        {
            var userEmail = HttpContext.Session.GetString("Email");
            if (string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not logged in" });

            try
            {
                var availableMembers = new List<object>();

                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    var query = @"SELECT s.id, s.firstname, s.lastname, s.email, s.photo
                                 FROM students s
                                 WHERE s.status = 'Active'
                                 AND s.email NOT IN (
                                     SELECT student_email FROM group_members WHERE group_id = @GroupId
                                 )
                                 AND s.email != @UserEmail
                                 ORDER BY s.firstname, s.lastname";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        command.Parameters.AddWithValue("@UserEmail", userEmail);

                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                byte[] photoData = null;
                                if (reader["photo"] != DBNull.Value)
                                    photoData = (byte[])reader["photo"];

                                string photoBase64 = photoData != null ? Convert.ToBase64String(photoData) : null;

                                availableMembers.Add(new
                                {
                                    userId = reader["id"].ToString(),
                                    firstName = reader["firstname"].ToString(),
                                    lastName = reader["lastname"].ToString(),
                                    fullName = $"{reader["firstname"]} {reader["lastname"]}",
                                    email = reader["email"].ToString(),
                                    photoBase64 = photoBase64
                                });
                            }
                        }
                    }
                }

                return Json(new { success = true, availableMembers = availableMembers });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error getting available members: {ex.Message}");
                return Json(new { success = false, message = "Error loading available members" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> AddMembersToGroup([FromBody] AddMembersModel model)
        {
            var userEmail = HttpContext.Session.GetString("Email");
            if (string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not logged in" });

            if (model.MemberEmails == null || !model.MemberEmails.Any())
                return Json(new { success = false, message = "No members selected" });

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    var checkQuery = "SELECT created_by FROM `groups` WHERE group_id = @GroupId";
                    using (var command = new MySqlCommand(checkQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", model.GroupId);
                        var createdBy = command.ExecuteScalar()?.ToString();

                        if (createdBy != userEmail)
                            return Json(new { success = false, message = "Only group creator can add members" });
                    }

                    var insertQuery = "INSERT INTO group_members (group_id, student_email, joined_at) VALUES (@GroupId, @StudentEmail, NOW())";

                    foreach (var memberEmail in model.MemberEmails)
                    {
                        using (var command = new MySqlCommand(insertQuery, connection))
                        {
                            command.Parameters.AddWithValue("@GroupId", model.GroupId);
                            command.Parameters.AddWithValue("@StudentEmail", memberEmail);
                            command.ExecuteNonQuery();
                        }
                    }

                    await _chatHub.Clients.Group($"group_{model.GroupId}").SendAsync("GroupMembersAdded",
                        new { groupId = model.GroupId, memberEmails = model.MemberEmails });

                    return Json(new { success = true, message = "Members added successfully" });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error adding members: {ex.Message}");
                return Json(new { success = false, message = "Error adding members to group" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> UpdateGroup([FromForm] UpdateGroupModel model)
        {
            var userEmail = HttpContext.Session.GetString("Email");
            if (string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not logged in" });

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    var checkQuery = "SELECT created_by FROM `groups` WHERE group_id = @GroupId";
                    using (var command = new MySqlCommand(checkQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", model.GroupId);
                        var createdBy = command.ExecuteScalar()?.ToString();

                        if (createdBy != userEmail)
                            return Json(new { success = false, message = "Only group creator can edit group" });
                    }

                    string query;
                    MySqlCommand updateCommand;
                    string groupImageBase64 = null;

                    if (model.GroupImage != null && model.GroupImage.Length > 0)
                    {
                        using (var memoryStream = new MemoryStream())
                        {
                            model.GroupImage.CopyTo(memoryStream);
                            var imageData = memoryStream.ToArray();
                            groupImageBase64 = Convert.ToBase64String(imageData);

                            query = "UPDATE `groups` SET group_name = @GroupName, group_image = @GroupImage, updated_at = NOW() WHERE group_id = @GroupId";
                            updateCommand = new MySqlCommand(query, connection);
                            updateCommand.Parameters.AddWithValue("@GroupName", model.GroupName);
                            updateCommand.Parameters.AddWithValue("@GroupImage", imageData);
                            updateCommand.Parameters.AddWithValue("@GroupId", model.GroupId);
                        }
                    }
                    else
                    {
                        query = "UPDATE `groups` SET group_name = @GroupName, updated_at = NOW() WHERE group_id = @GroupId";
                        updateCommand = new MySqlCommand(query, connection);
                        updateCommand.Parameters.AddWithValue("@GroupName", model.GroupName);
                        updateCommand.Parameters.AddWithValue("@GroupId", model.GroupId);
                    }

                    int rowsAffected = updateCommand.ExecuteNonQuery();

                    if (rowsAffected > 0)
                    {
                        if (groupImageBase64 == null)
                        {
                            var getImageQuery = "SELECT group_image FROM `groups` WHERE group_id = @GroupId";
                            using (var getImageCommand = new MySqlCommand(getImageQuery, connection))
                            {
                                getImageCommand.Parameters.AddWithValue("@GroupId", model.GroupId);
                                var result = getImageCommand.ExecuteScalar();
                                if (result != null && result != DBNull.Value)
                                {
                                    var existingImage = (byte[])result;
                                    groupImageBase64 = Convert.ToBase64String(existingImage);
                                }
                            }
                        }

                        await BroadcastGroupUpdate(model.GroupId, model.GroupName, groupImageBase64);

                        return Json(new
                        {
                            success = true,
                            message = "Group updated successfully",
                            groupImageBase64 = groupImageBase64
                        });
                    }
                    else
                    {
                        return Json(new { success = false, message = "Failed to update group" });
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error updating group: {ex.Message}");
                return Json(new { success = false, message = "Error updating group" });
            }
        }

        // ========================================
        // DELETE MESSAGE
        // ========================================

        [HttpPost]
        public async Task<IActionResult> DeleteMessage(int messageId, string receiverType, string receiverId)
        {
            var userId = HttpContext.Session.GetString("UserId");
            var userEmail = HttpContext.Session.GetString("Email");

            if (string.IsNullOrEmpty(userId))
                return Json(new { success = false, message = "User not authenticated" });

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    await connection.OpenAsync();

                    // CHANGE TO:
                    string checkQuery = receiverType == "user"
                        ? @"SELECT m.*, 
       CASE WHEN m.sender_email = @UserEmail THEN 'sender' 
            ELSE 'unauthorized' END as user_role
       FROM messages m
       WHERE m.id = @MessageId"
                        : @"SELECT gm.*, 
       CASE WHEN gm.sender_email = @UserEmail THEN 'sender' 
            ELSE 'unauthorized' END as user_role
       FROM group_messages gm
       WHERE gm.message_id = @MessageId";

                    using (var checkCommand = new MySqlCommand(checkQuery, connection))
                    {
                        checkCommand.Parameters.AddWithValue("@MessageId", messageId);
                        checkCommand.Parameters.AddWithValue("@UserEmail", userEmail);

                        using (var reader = await checkCommand.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return Json(new { success = false, message = "Message not found" });

                            string userRole = reader["user_role"].ToString();

                            if (userRole != "sender")
                                return Json(new { success = false, message = "You can only delete your own messages" });

                            string filePath = reader["file_path"]?.ToString();
                            string imagePath = null;
                            try { imagePath = reader["image_path"]?.ToString(); } catch { }

                            await reader.CloseAsync();

                            string relativePath = !string.IsNullOrEmpty(filePath) ? filePath : imagePath;
                            if (!string.IsNullOrEmpty(relativePath))
                            {
                                var cleanPath = relativePath.TrimStart('/');
                                var fullPath = Path.Combine("wwwroot", cleanPath);

                                if (System.IO.File.Exists(fullPath))
                                    System.IO.File.Delete(fullPath);
                            }

                            // CHANGE TO:
                            string deleteQuery = receiverType == "user"
                                ? "DELETE FROM messages WHERE id = @MessageId"
                                : "DELETE FROM group_messages WHERE message_id = @MessageId";
                            using (var deleteCommand = new MySqlCommand(deleteQuery, connection))
                            {
                                deleteCommand.Parameters.AddWithValue("@MessageId", messageId);
                                int rowsAffected = await deleteCommand.ExecuteNonQueryAsync();

                                if (rowsAffected > 0)
                                {
                                    if (receiverType == "user")
                                    {
                                        await _chatHub.Clients.Group($"user_{receiverId}").SendAsync("MessageDeleted",
                                            new { messageId = messageId, deletedBy = userId });
                                    }
                                    else
                                    {
                                        await _chatHub.Clients.Group($"group_{receiverId}").SendAsync("GroupMessageDeleted",
                                            new { messageId = messageId, deletedBy = userId, groupId = receiverId });
                                    }

                                    return Json(new { success = true, message = "Message deleted successfully" });
                                }

                                return Json(new { success = false, message = "Failed to delete message from database" });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error deleting message: {ex.Message}");
                return Json(new { success = false, message = $"Error: {ex.Message}" });
            }
        }

        [HttpGet]
        public async Task<IActionResult> CanDeleteMessage(int messageId, string receiverType)
        {
            var userId = HttpContext.Session.GetString("UserId");
            var userEmail = HttpContext.Session.GetString("Email");

            if (string.IsNullOrEmpty(userId))
                return Json(new { success = false, canDelete = false });

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    await connection.OpenAsync();

                    // CHANGE TO:
                    string query = receiverType == "user"
                        ? @"SELECT sender_email FROM messages WHERE id = @MessageId"
                        : @"SELECT sender_email FROM group_messages WHERE message_id = @MessageId";
                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@MessageId", messageId);
                        var senderEmail = await command.ExecuteScalarAsync() as string;
                        bool canDelete = senderEmail == userEmail;
                        return Json(new { success = true, canDelete = canDelete });
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error checking delete permission: {ex.Message}");
                return Json(new { success = false, canDelete = false });
            }
        }

        // ========================================
        // VIDEO CALL ENDPOINTS
        // ========================================

        [HttpPost]
        public async Task<IActionResult> StartVideoCall([FromBody] StartCallRequest request)
        {
            try
            {
                var userId = HttpContext.Session.GetString("UserId");
                if (string.IsNullOrEmpty(userId))
                    return Json(new { success = false, message = "User not authenticated" });

                var callId = Guid.NewGuid().ToString();

                await _videoCallHistoryService.StartCallAsync(
                    callId, int.Parse(userId), request.ReceiverType, request.ReceiverId, "Video");

                return Json(new { success = true, callId = callId, message = "Call started successfully" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error starting video call");
                return Json(new { success = false, message = $"Error starting call: {ex.Message}" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> UpdateCallStatus([FromBody] UpdateCallStatusRequest request)
        {
            try
            {
                var success = await _videoCallHistoryService.UpdateCallStatusAsync(request.CallId, request.Status);
                return Json(new { success = success });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating call status");
                return Json(new { success = false, message = "Error updating call status" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> EndVideoCall([FromBody] EndCallRequest request)
        {
            try
            {
                var success = await _videoCallHistoryService.UpdateCallStatusAsync(request.CallId, request.Status);
                return Json(new { success = success });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error ending video call");
                return Json(new { success = false, message = "Error ending call" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> SaveCallDurationMessage([FromBody] SaveCallDurationRequest request)
        {
            try
            {
                var userId = HttpContext.Session.GetString("UserId");
                var userEmail = HttpContext.Session.GetString("Email");
                var userName = HttpContext.Session.GetString("FirstName") + " " + HttpContext.Session.GetString("LastName");

                if (string.IsNullOrEmpty(userId))
                    return Json(new { success = false, message = "User not authenticated" });

                if (request.CallType == "Group" && !string.IsNullOrEmpty(request.GroupId))
                    await SaveGroupCallDurationMessage(request, userEmail, userName);
                else
                    await SaveIndividualCallDurationMessage(request, userEmail);

                await _videoCallHistoryService.UpdateCallStatusAsync(request.CallId, "Completed");
                await _videoCallHistoryService.UpdateCallDurationAsync(request.CallId, request.Duration);

                return Json(new { success = true, message = "Call duration saved successfully" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saving call duration message");
                return Json(new { success = false, message = "Error saving call duration" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> AddCallParticipant([FromBody] AddCallParticipantRequest request)
        {
            try
            {
                var userId = HttpContext.Session.GetString("UserId");
                if (string.IsNullOrEmpty(userId))
                    return Json(new { success = false, message = "User not authenticated" });

                var success = await _videoCallParticipantService.AddParticipantAsync(
                    request.CallId, request.UserId, request.Status);

                return Json(new { success = success });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error adding call participant");
                return Json(new { success = false, message = "Error adding participant" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> UpdateCallParticipantStatus([FromBody] UpdateCallParticipantStatusRequest request)
        {
            try
            {
                var userId = HttpContext.Session.GetString("UserId");
                if (string.IsNullOrEmpty(userId))
                    return Json(new { success = false, message = "User not authenticated" });

                DateTime? joinedAt = null;
                if (!string.IsNullOrEmpty(request.JoinedAt))
                    joinedAt = DateTime.Parse(request.JoinedAt);

                var success = await _videoCallParticipantService.UpdateParticipantStatusAsync(
                    request.CallId, request.UserId, request.Status, joinedAt);

                return Json(new { success = success });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating call participant status");
                return Json(new { success = false, message = "Error updating participant status" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> UpdateCallParticipantDuration([FromBody] UpdateCallParticipantDurationRequest request)
        {
            try
            {
                var userId = HttpContext.Session.GetString("UserId");
                if (string.IsNullOrEmpty(userId))
                    return Json(new { success = false, message = "User not authenticated" });

                var success = await _videoCallParticipantService.UpdateParticipantDurationAsync(
                    request.CallId, request.UserId, request.Duration);

                return Json(new { success = success });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating call participant duration");
                return Json(new { success = false, message = "Error updating participant duration" });
            }
        }

        [HttpPost]
        public async Task<IActionResult> UpdateCallParticipants([FromBody] UpdateParticipantsRequest request)
        {
            try
            {
                var success = await _videoCallHistoryService.UpdateParticipantsCountAsync(
                    request.CallId, request.ParticipantsCount);

                return Json(new { success = success });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating call participants");
                return Json(new { success = false, message = "Error updating participants" });
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetCallDetails(string callId)
        {
            try
            {
                var userId = HttpContext.Session.GetString("UserId");
                if (string.IsNullOrEmpty(userId))
                    return Json(new { success = false, message = "User not authenticated" });

                var callDetails = await _videoCallParticipantService.GetCallDetailsAsync(callId);
                return Json(new { success = true, callDetails = callDetails });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting call details");
                return Json(new { success = false, message = "Error getting call details" });
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetCallHistory()
        {
            try
            {
                var userId = HttpContext.Session.GetString("UserId");
                if (string.IsNullOrEmpty(userId))
                    return Json(new { success = false, message = "User not authenticated" });

                var callHistory = await _videoCallHistoryService.GetCallHistoryAsync(int.Parse(userId));
                return Json(new { success = true, callHistory = callHistory });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting call history");
                return Json(new { success = false, message = "Error getting call history" });
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetDetailedCallHistory()
        {
            try
            {
                var userIdStr = HttpContext.Session.GetString("UserId");
                if (string.IsNullOrEmpty(userIdStr) || !int.TryParse(userIdStr, out int userId))
                    return Json(new { success = false, message = "User not authenticated" });

                var callHistory = await _videoCallParticipantService.GetUserCallHistoryAsync(userId);
                return Json(new { success = true, callHistory = callHistory });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting detailed call history");
                return Json(new { success = false, message = "Error getting call history" });
            }
        }

        // ========================================
        // PRIVATE DATA ACCESS METHODS
        // ========================================

        // FIX: Removed PostgreSQL syntax s.id::text � now uses integer comparison directly
        private List<UserInfo> GetAllUsersWithLastMessage(string currentUserId, string currentUserEmail)
        {
            var users = new List<UserInfo>();

            if (!int.TryParse(currentUserId, out int currentUserIdInt))
            {
                Console.WriteLine($"[GetAllUsersWithLastMessage] Invalid userId: {currentUserId}, falling back");
                return GetAllUsers(currentUserId);
            }

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    // FIX: Replaced s.id::text (PostgreSQL) with integer comparison (MySQL)
                    // FIX: Replaced NULLS LAST (PostgreSQL) with CASE WHEN for MySQL compatibility
                    string query = @"
                        SELECT 
                            s.id, 
                            s.firstname, 
                            s.lastname, 
                            s.email, 
                            s.status, 
                            s.photo,
                            COALESCE(MAX(m.sent_at), '0001-01-01') as last_message_time,
                            COUNT(CASE 
                                WHEN LOWER(m.receiver_email) = LOWER(@CurrentUserEmail) 
                                AND m.is_read = 0 
                                AND LOWER(m.sender_email) = LOWER(s.email) 
                                THEN 1 
                            END) as unread_count,
                            COALESCE(
                                (SELECT m2.message 
                                 FROM messages m2 
                                 WHERE (LOWER(m2.sender_email) = LOWER(s.email) AND LOWER(m2.receiver_email) = LOWER(@CurrentUserEmail))
                                    OR (LOWER(m2.sender_email) = LOWER(@CurrentUserEmail) AND LOWER(m2.receiver_email) = LOWER(s.email))
                                 ORDER BY m2.sent_at DESC 
                                 LIMIT 1), 
                            '') as last_message_preview
                        FROM students s
                        LEFT JOIN messages m ON (
                            (LOWER(m.sender_email) = LOWER(s.email) AND LOWER(m.receiver_email) = LOWER(@CurrentUserEmail)) 
                            OR 
                            (LOWER(m.sender_email) = LOWER(@CurrentUserEmail) AND LOWER(m.receiver_email) = LOWER(s.email))
                        )
                        WHERE s.status = 'Active' 
                        AND s.id != @CurrentUserId
                        GROUP BY s.id, s.firstname, s.lastname, s.email, s.status, s.photo
                        ORDER BY 
                            CASE WHEN MAX(m.sent_at) IS NULL THEN 1 ELSE 0 END ASC,
                            MAX(m.sent_at) DESC,
                            s.firstname ASC,
                            s.lastname ASC";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        // FIX: Pass as integer, not string � avoids type mismatch in comparison
                        command.Parameters.AddWithValue("@CurrentUserId", currentUserIdInt);
                        command.Parameters.AddWithValue("@CurrentUserEmail", currentUserEmail);

                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string userId = reader["id"].ToString();
                                string firstName = reader["firstname"].ToString();
                                string lastName = reader["lastname"].ToString();
                                string email = reader["email"].ToString();
                                DateTime lastMessageTime = reader["last_message_time"] != DBNull.Value
                                    ? Convert.ToDateTime(reader["last_message_time"])
                                    : DateTime.MinValue;
                                int unreadCount = Convert.ToInt32(reader["unread_count"]);
                                string lastMessagePreview = reader["last_message_preview"].ToString();

                                byte[] photoData = null;
                                if (reader["photo"] != DBNull.Value)
                                    photoData = (byte[])reader["photo"];

                                users.Add(new UserInfo
                                {
                                    UserId = userId,
                                    FirstName = firstName,
                                    LastName = lastName,
                                    FullName = $"{firstName} {lastName}",
                                    Email = email,
                                    PhotoData = photoData,
                                    LastMessageTime = lastMessageTime,
                                    UnreadCount = unreadCount,
                                    LastMessagePreview = lastMessagePreview
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GetAllUsersWithLastMessage] Error: {ex.Message}");
                Console.WriteLine($"[GetAllUsersWithLastMessage] Falling back to GetAllUsers � ORDER WILL BE WRONG");
                return GetAllUsers(currentUserId);
            }

            return users;
        }

        private List<GroupInfo> GetUserGroups(string userEmail)
        {
            var groups = new List<GroupInfo>();
            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    EnsureGroupMessagesTableExists(connection);
                    EnsureGroupMessageReadStatusTableExists(connection);

                    var query = @"
                SELECT g.group_id, g.group_name, g.created_by, g.created_at, g.group_image,
                       g.updated_at, g.last_activity,
                       (SELECT COUNT(*) FROM group_members gm2 WHERE gm2.group_id = g.group_id) as member_count
                FROM `groups` g
                INNER JOIN group_members gm ON g.group_id = gm.group_id
                WHERE LOWER(TRIM(gm.student_email)) = LOWER(TRIM(@UserEmail))
                ORDER BY g.last_activity DESC";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@UserEmail", userEmail);
                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                byte[] groupImage = null;
                                if (reader["group_image"] != DBNull.Value)
                                    groupImage = (byte[])reader["group_image"];

                                groups.Add(new GroupInfo
                                {
                                    GroupId = Convert.ToInt32(reader["group_id"]),
                                    GroupName = reader["group_name"].ToString(),
                                    CreatedBy = reader["created_by"].ToString(),
                                    CreatedAt = Convert.ToDateTime(reader["created_at"]),
                                    GroupImage = groupImage,
                                    UpdatedAt = Convert.ToDateTime(reader["updated_at"]),
                                    LastActivity = Convert.ToDateTime(reader["last_activity"]),
                                    MemberCount = Convert.ToInt32(reader["member_count"]),
                                    LastMessageTime = Convert.ToDateTime(reader["last_activity"]),
                                    UnreadCount = 0
                                });
                            }
                        }
                    }

                    // Get unread counts separately
                    foreach (var group in groups)
                    {
                        try
                        {
                            var unreadQuery = @"
                        SELECT COUNT(*) as unread_count
                        FROM group_messages gm3
                        WHERE gm3.group_id = @GroupId
                        AND gm3.sender_email != @UserEmail
                        AND NOT EXISTS (
                            SELECT 1 FROM group_message_read_status gmrs
                            WHERE gmrs.group_message_id = gm3.message_id
                            AND gmrs.user_email = @UserEmail
                            AND gmrs.has_read = TRUE
                        )";

                            using (var unreadCmd = new MySqlCommand(unreadQuery, connection))
                            {
                                unreadCmd.Parameters.AddWithValue("@GroupId", group.GroupId);
                                unreadCmd.Parameters.AddWithValue("@UserEmail", userEmail);
                                group.UnreadCount = Convert.ToInt32(unreadCmd.ExecuteScalar());
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[GetUserGroups] Unread count error for group {group.GroupId}: {ex.Message}");
                            group.UnreadCount = 0;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GetUserGroups] ERROR: {ex.Message}");
                Console.WriteLine($"[GetUserGroups] STACK: {ex.StackTrace}");
            }
            return groups;
        }

        private List<ChatMessage> GetMessages(string currentUserEmail, string otherUserEmail)
        {
            var messages = new List<ChatMessage>();

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    var query = @"SELECT m.*, 
                                 s1.firstname as sender_firstname, s1.lastname as sender_lastname,
                                 s2.firstname as receiver_firstname, s2.lastname as receiver_lastname
                                 FROM messages m
                                 LEFT JOIN students s1 ON m.sender_email = s1.email
                                 LEFT JOIN students s2 ON m.receiver_email = s2.email
                                 WHERE (m.sender_email = @CurrentUserEmail AND m.receiver_email = @OtherUserEmail)
                                 OR (m.sender_email = @OtherUserEmail AND m.receiver_email = @CurrentUserEmail)
                                 ORDER BY m.sent_at ASC";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@CurrentUserEmail", currentUserEmail);
                        command.Parameters.AddWithValue("@OtherUserEmail", otherUserEmail);

                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                var message = new ChatMessage
                                {
                                    MessageId = Convert.ToInt32(reader["id"]),
                                    SenderEmail = reader["sender_email"].ToString(),
                                    ReceiverEmail = reader["receiver_email"].ToString(),
                                    SenderName = $"{reader["sender_firstname"]} {reader["sender_lastname"]}",
                                    ReceiverName = $"{reader["receiver_firstname"]} {reader["receiver_lastname"]}",
                                    MessageText = reader["message"]?.ToString() ?? "",
                                    SentAt = DateTime.SpecifyKind(Convert.ToDateTime(reader["sent_at"]), DateTimeKind.Utc),
                                    IsRead = Convert.ToBoolean(reader["is_read"]),
                                    IsCurrentUserSender = reader["sender_email"].ToString() == currentUserEmail,
                                    FilePath = reader["file_path"]?.ToString(),
                                    ImagePath = reader["image_path"]?.ToString(),
                                    FileName = reader["file_name"]?.ToString(),
                                    FileOriginalName = reader["file_original_name"]?.ToString(),
                                    IsCallMessage = reader["is_call_message"] != DBNull.Value && Convert.ToBoolean(reader["is_call_message"]),
                                    CallDuration = reader["call_duration"]?.ToString(),
                                    CallStatus = reader["call_status"]?.ToString()
                                };
                                messages.Add(message);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error fetching messages: {ex.Message}");
            }

            return messages;
        }

        private List<GroupMessage> GetGroupMessagesByGroupId(int groupId, string currentUserEmail)
        {
            var messages = new List<GroupMessage>();

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    // SIMPLIFIED - removed complex read status join
                    var query = @"SELECT 
                    gm.message_id as id,
                    gm.group_id,
                            gm.sender_email,
                            gm.message,
                            gm.sent_at,
                            COALESCE(CONCAT(s.firstname, ' ', s.lastname), gm.sender_email) as sender_name,
                            CASE WHEN gm.sender_email = @CurrentUserEmail 
                                 THEN 1 ELSE 0 END as is_current_user_sender
                         FROM group_messages gm
                         LEFT JOIN students s ON gm.sender_email = s.email
                         WHERE gm.group_id = @GroupId
                         ORDER BY gm.sent_at ASC";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        command.Parameters.AddWithValue("@CurrentUserEmail", currentUserEmail);

                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                // Handle optional columns safely
                                string filePath = null;
                                string imagePath = null;
                                string fileOriginalName = null;

                                try { filePath = reader["file_path"]?.ToString(); } catch { }
                                try { imagePath = reader["image_path"]?.ToString(); } catch { }
                                try { fileOriginalName = reader["file_original_name"]?.ToString(); } catch { }

                                messages.Add(new GroupMessage
                                {
                                    MessageId = Convert.ToInt32(reader["id"]),
                                    GroupId = Convert.ToInt32(reader["group_id"]),
                                    SenderEmail = reader["sender_email"].ToString(),
                                    SenderName = reader["sender_name"].ToString(),
                                    MessageText = reader["message"]?.ToString() ?? "",
                                    ImagePath = imagePath,
                                    FilePath = filePath,
                                    FileOriginalName = fileOriginalName,
                                    SentAt = DateTime.SpecifyKind(
                                        Convert.ToDateTime(reader["sent_at"]),
                                        DateTimeKind.Utc),
                                    IsRead = false,
                                    IsCurrentUserSender = Convert.ToInt32(
                                        reader["is_current_user_sender"]) == 1
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ GetGroupMessagesByGroupId ERROR: {ex.Message}");
                Console.WriteLine($"❌ Stack: {ex.StackTrace}");
            }

            return messages;
        }

        private UserInfo GetUserById(string userId)
        {
            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    var query = "SELECT id, firstname, lastname, email, photo FROM students WHERE id = @UserId";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        if (int.TryParse(userId, out int id))
                            command.Parameters.AddWithValue("@UserId", id);
                        else
                            return null;

                        using (var reader = command.ExecuteReader())
                        {
                            if (reader.Read())
                            {
                                byte[] photoData = null;
                                if (reader["photo"] != DBNull.Value)
                                    photoData = (byte[])reader["photo"];

                                return new UserInfo
                                {
                                    UserId = reader["id"].ToString(),
                                    FirstName = reader["firstname"].ToString(),
                                    LastName = reader["lastname"].ToString(),
                                    FullName = $"{reader["firstname"]} {reader["lastname"]}",
                                    Email = reader["email"].ToString(),
                                    PhotoData = photoData
                                };
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error fetching user: {ex.Message}");
            }

            return null;
        }

        private List<UserInfo> GetAllUsers(string currentUserId)
        {
            var users = new List<UserInfo>();

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    string query = "SELECT id, firstname, lastname, email, status, photo FROM students WHERE status = 'Active' AND id != @CurrentUserId";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        if (int.TryParse(currentUserId, out int id))
                            command.Parameters.AddWithValue("@CurrentUserId", id);
                        else
                            return users;

                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                byte[] photoData = null;
                                if (reader["photo"] != DBNull.Value)
                                    photoData = (byte[])reader["photo"];

                                users.Add(new UserInfo
                                {
                                    UserId = reader["id"].ToString(),
                                    FirstName = reader["firstname"].ToString(),
                                    LastName = reader["lastname"].ToString(),
                                    FullName = $"{reader["firstname"]} {reader["lastname"]}",
                                    Email = reader["email"].ToString(),
                                    PhotoData = photoData
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error fetching users: {ex.Message}");
            }

            return users;
        }

        private bool IsUserActive(string userId)
        {
            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    var query = "SELECT COUNT(*) FROM students WHERE id = @UserId AND status = 'Active'";
                    using (var command = new MySqlCommand(query, connection))
                    {
                        if (int.TryParse(userId, out int id))
                        {
                            command.Parameters.AddWithValue("@UserId", id);
                            long result = (long)command.ExecuteScalar();
                            return result > 0;
                        }
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error checking user status: {ex.Message}");
                return false;
            }
        }

        private Dictionary<string, int> GetUnreadMessagesCount(string userEmail)
        {
            var unreadCounts = new Dictionary<string, int>();

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    EnsureGroupMessagesTableExists(connection);
                    EnsureGroupMessageReadStatusTableExists(connection);

                    // Individual messages unread count
                    var individualQuery = @"
                SELECT s.id as user_id, COUNT(*) as unread_count
                FROM messages m
                INNER JOIN students s ON m.sender_email = s.email
                WHERE m.receiver_email = @UserEmail
                AND m.is_read = 0
                AND m.sender_email != @UserEmail
                GROUP BY s.id";

                    using (var command = new MySqlCommand(individualQuery, connection))
                    {
                        command.Parameters.AddWithValue("@UserEmail", userEmail);
                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                var userId = reader["user_id"].ToString();
                                var count = Convert.ToInt32(reader["unread_count"]);
                                unreadCounts[$"user_{userId}"] = count;
                            }
                        }
                    }

                    // Group messages unread count
                    var groupQuery = @"
                SELECT g.group_id, COUNT(*) as unread_count
                FROM group_messages gm
                INNER JOIN `groups` g ON gm.group_id = g.group_id
                INNER JOIN group_members gm2 ON g.group_id = gm2.group_id
                WHERE gm2.student_email = @UserEmail
                AND gm.sender_email != @UserEmail
                AND NOT EXISTS (
                    SELECT 1 FROM group_message_read_status gmrs
                    WHERE gmrs.group_message_id = gm.message_id
                    AND gmrs.user_email = @UserEmail
                    AND gmrs.has_read = TRUE
                )
                GROUP BY g.group_id";

                    using (var command = new MySqlCommand(groupQuery, connection))
                    {
                        command.Parameters.AddWithValue("@UserEmail", userEmail);
                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                var groupId = reader["group_id"].ToString();
                                var count = Convert.ToInt32(reader["unread_count"]);
                                unreadCounts[$"group_{groupId}"] = count;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error in GetUnreadMessagesCount: {ex.Message}");
            }

            return unreadCounts;
        }

        private bool MarkMessagesAsRead(string userEmail, string otherUserEmail)
        {
            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();

                    var query = @"UPDATE messages 
                                 SET is_read = 1 
                                 WHERE receiver_email = @UserEmail 
                                 AND sender_email = @OtherUserEmail 
                                 AND is_read = 0";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@UserEmail", userEmail);
                        command.Parameters.AddWithValue("@OtherUserEmail", otherUserEmail);
                        int rowsAffected = command.ExecuteNonQuery();
                        return rowsAffected >= 0;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error in MarkMessagesAsRead: {ex.Message}");
                return false;
            }
        }

        private bool MarkGroupMessagesAsReadForUser(string userEmail, int groupId)
        {
            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    EnsureGroupMessagesTableExists(connection);
                    EnsureGroupMessageReadStatusTableExists(connection);

                    var getUnreadMessagesQuery = @"
                SELECT gm.message_id as id
                FROM group_messages gm
                INNER JOIN group_members gmm ON gm.group_id = gmm.group_id
                WHERE gm.group_id = @GroupId
                AND gmm.student_email = @UserEmail
                AND gm.sender_email != @UserEmail
                AND NOT EXISTS (
                    SELECT 1 FROM group_message_read_status gmrs
                    WHERE gmrs.group_message_id = gm.message_id
                    AND gmrs.user_email = @UserEmail
                    AND gmrs.has_read = TRUE
                )";

                    var unreadMessageIds = new List<int>();
                    using (var command = new MySqlCommand(getUnreadMessagesQuery, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);
                        command.Parameters.AddWithValue("@UserEmail", userEmail);

                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                                unreadMessageIds.Add(Convert.ToInt32(reader["id"]));
                        }
                    }

                    if (unreadMessageIds.Count > 0)
                    {
                        var insertQuery = @"
                    INSERT INTO group_message_read_status 
                        (group_message_id, user_email, has_read, read_at)
                    VALUES (@MessageId, @UserEmail, TRUE, NOW())
                    ON DUPLICATE KEY UPDATE has_read = TRUE, read_at = NOW()";

                        foreach (var messageId in unreadMessageIds)
                        {
                            using (var command = new MySqlCommand(insertQuery, connection))
                            {
                                command.Parameters.AddWithValue("@MessageId", messageId);
                                command.Parameters.AddWithValue("@UserEmail", userEmail);
                                command.ExecuteNonQuery();
                            }
                        }
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error in MarkGroupMessagesAsReadForUser: {ex.Message}");
                return false;
            }
        }

        private List<CombinedChatEntry> GetUnifiedChatsInternal(string currentUserId, string currentUserEmail,
            string selectedUserId = null, string selectedGroupId = null)
        {
            try
            {
                var users = GetAllUsersWithLastMessage(currentUserId, currentUserEmail);
                var groups = GetUserGroups(currentUserEmail);
                return BuildCombinedChats(users, groups, selectedUserId, selectedGroupId);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GetUnifiedChatsInternal] ERROR: {ex.Message}");
                return new List<CombinedChatEntry>();
            }
        }

        [HttpGet]
        public IActionResult GetUnifiedChats()
        {
            var userId = HttpContext.Session.GetString("UserId");
            var userEmail = HttpContext.Session.GetString("Email");

            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(userEmail))
                return Json(new { success = false, message = "User not authenticated" });

            var chats = GetUnifiedChatsInternal(userId, userEmail, null, null);
            return Json(new { success = true, chats });
        }

        private async Task<List<string>> GetGroupMemberIdsAsync(int groupId)
        {
            var memberIds = new List<string>();

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    var query = @"SELECT s.id 
                                 FROM group_members gm
                                 INNER JOIN students s ON gm.student_email = s.email
                                 WHERE gm.group_id = @GroupId";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);

                        using (var reader = await command.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                                memberIds.Add(reader["id"].ToString());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error getting group members: {ex.Message}");
            }

            return memberIds;
        }

        private List<string> GetGroupMemberIds(int groupId)
        {
            var memberIds = new List<string>();

            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    var query = @"SELECT s.id 
                                 FROM group_members gm
                                 INNER JOIN students s ON gm.student_email = s.email
                                 WHERE gm.group_id = @GroupId";

                    using (var command = new MySqlCommand(query, connection))
                    {
                        command.Parameters.AddWithValue("@GroupId", groupId);

                        using (var reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                                memberIds.Add(reader["id"].ToString());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error getting group members: {ex.Message}");
            }

            return memberIds;
        }

        private bool IsGroupId(int id)
        {
            try
            {
                using (var connection = new MySqlConnection(connectionString))
                {
                    connection.Open();
                    using (var cmd = new MySqlCommand("SELECT count(*) FROM `groups` WHERE group_id = @id", connection))
                    {
                        cmd.Parameters.AddWithValue("@id", id);
                        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
                    }
                }
            }
            catch { return false; }
        }

        private void EnsureGroupMessagesTableExists(MySqlConnection connection)
        {
            try
            {
                var checkColumnQuery = @"
            SELECT COUNT(*) FROM information_schema.columns 
            WHERE table_schema = DATABASE()
            AND table_name = 'group_messages' 
            AND column_name = 'message_id'";

                bool hasMessageId = false;
                using (var cmd = new MySqlCommand(checkColumnQuery, connection))
                    hasMessageId = Convert.ToInt32(cmd.ExecuteScalar()) > 0;

                if (!hasMessageId)
                {
                    var alterQuery = @"ALTER TABLE group_messages 
                               ADD COLUMN message_id BIGINT AUTO_INCREMENT PRIMARY KEY FIRST";
                    using (var cmd = new MySqlCommand(alterQuery, connection))
                        cmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error ensuring group_messages schema: {ex.Message}");
            }
        }

        private void EnsureGroupMessageReadStatusTableExists(MySqlConnection connection)
        {
            try
            {
                var createTableQuery = @"
            CREATE TABLE IF NOT EXISTS group_message_read_status (
                id INT AUTO_INCREMENT PRIMARY KEY,
                group_message_id BIGINT NOT NULL,
                user_email VARCHAR(255) NOT NULL,
                has_read BOOLEAN DEFAULT FALSE,
                read_at TIMESTAMP NULL,
                created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
                UNIQUE KEY uq_msg_user (group_message_id, user_email)
            )";

                using (var command = new MySqlCommand(createTableQuery, connection))
                    command.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error ensuring table exists: {ex.Message}");
            }
        }

        private async Task SaveIndividualCallDurationMessage(SaveCallDurationRequest request, string userEmail)
        {
            using (var connection = new MySqlConnection(connectionString))
            {
                await connection.OpenAsync();

                var receiverEmail = await GetUserEmailById(request.ReceiverId);
                if (string.IsNullOrEmpty(receiverEmail))
                    throw new Exception("Receiver not found");

                var callMessage = $"Video call ended (Duration: {request.FormattedDuration})";

                var query = @"INSERT INTO messages (sender_email, receiver_email, message, sent_at, is_read, is_call_message, call_duration, call_status) 
                             VALUES (@SenderEmail, @ReceiverEmail, @Message, NOW(), 0, 1, @CallDuration, @CallStatus)";

                using (var command = new MySqlCommand(query, connection))
                {
                    command.Parameters.AddWithValue("@SenderEmail", userEmail);
                    command.Parameters.AddWithValue("@ReceiverEmail", receiverEmail);
                    command.Parameters.AddWithValue("@Message", callMessage);
                    command.Parameters.AddWithValue("@CallDuration", request.FormattedDuration);
                    command.Parameters.AddWithValue("@CallStatus", "Completed");
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        private async Task<string> GetUserEmailById(string userId)
        {
            using (var connection = new MySqlConnection(connectionString))
            {
                await connection.OpenAsync();

                var query = "SELECT email FROM students WHERE id = @UserId";
                using (var command = new MySqlCommand(query, connection))
                {
                    command.Parameters.AddWithValue("@UserId", int.Parse(userId));
                    var result = await command.ExecuteScalarAsync();
                    return result?.ToString();
                }
            }
        }

        private async Task SaveGroupCallDurationMessage(SaveCallDurationRequest request, string userEmail, string userName)
        {
            using (var connection = new MySqlConnection(connectionString))
            {
                await connection.OpenAsync();

                var callMessage = $"{userName} ended a video call (Duration: {request.FormattedDuration})";

                var query = @"INSERT INTO group_messages (group_id, sender_email, message, sent_at, is_read, is_call_message, call_duration, call_status) 
                             VALUES (@GroupId, @SenderEmail, @Message, NOW(), 0, 1, @CallDuration, @CallStatus)";

                using (var command = new MySqlCommand(query, connection))
                {
                    command.Parameters.AddWithValue("@GroupId", request.GroupId);
                    command.Parameters.AddWithValue("@SenderEmail", userEmail);
                    command.Parameters.AddWithValue("@Message", callMessage);
                    command.Parameters.AddWithValue("@CallDuration", request.FormattedDuration);
                    command.Parameters.AddWithValue("@CallStatus", "Completed");
                    await command.ExecuteNonQueryAsync();
                }

                var updateQuery = "UPDATE `groups` SET last_activity = NOW() WHERE group_id = @GroupId";
                using (var command = new MySqlCommand(updateQuery, connection))
                {
                    command.Parameters.AddWithValue("@GroupId", request.GroupId);
                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        // ========================================
        // DEBUG ENDPOINTS
        // ========================================

        [HttpGet]
        public IActionResult DebugUserStatus()
        {
            var userId = HttpContext.Session.GetString("UserId");
            var userEmail = HttpContext.Session.GetString("Email");
            var userName = HttpContext.Session.GetString("FirstName") + " " + HttpContext.Session.GetString("LastName");

            return Json(new
            {
                success = true,
                sessionUserId = userId,
                sessionEmail = userEmail,
                sessionUserName = userName,
                isAuthenticated = HttpContext.User?.Identity?.IsAuthenticated ?? false,
                connectionId = HttpContext.Connection?.Id
            });
        }

        [HttpPost]
        public IActionResult Logout()
        {
            HttpContext.Session.Clear();
            TempData["SuccessMessage"] = "You have been logged out successfully.";
            return RedirectToAction("UserLogin", "Account");
        }
    }

    // ========================================
    // REQUEST/RESPONSE MODELS
    // ========================================

    public class StartCallRequest
    {
        public string ReceiverId { get; set; }
        public string ReceiverType { get; set; }
    }

    public class UpdateCallStatusRequest
    {
        public string CallId { get; set; }
        public string Status { get; set; }
    }

    public class EndCallRequest
    {
        public string CallId { get; set; }
        public string Status { get; set; } = "Completed";
    }

    public class UpdateParticipantsRequest
    {
        public string CallId { get; set; }
        public int ParticipantsCount { get; set; }
    }

    public class CreateGroupModel
    {
        public string GroupName { get; set; }
        public IFormFile GroupImage { get; set; }
        public List<string> SelectedMembers { get; set; }
    }

    public class AddCallParticipantRequest
    {
        public string CallId { get; set; }
        public int UserId { get; set; }
        public string Status { get; set; }
    }

    public class UpdateCallParticipantStatusRequest
    {
        public string CallId { get; set; }
        public int UserId { get; set; }
        public string Status { get; set; }
        public string JoinedAt { get; set; }
    }

    public class UpdateCallParticipantDurationRequest
    {
        public string CallId { get; set; }
        public int UserId { get; set; }
        public int Duration { get; set; }
    }

    public class AddMembersModel
    {
        public int GroupId { get; set; }
        public List<string> MemberEmails { get; set; }
    }

    public class MessageViewModel
    {
        public bool IsCallMessage { get; set; }
        public string CallDuration { get; set; }
        public string CallStatus { get; set; }
        public List<CallParticipantInfo> Participants { get; set; }
    }

    public class CallParticipantInfo
    {
        public string UserName { get; set; }
        public int Duration { get; set; }
        public string FormattedDuration { get; set; }
    }

    public class SaveCallDurationRequest
    {
        public string CallId { get; set; }
        public string ReceiverId { get; set; }
        public string GroupId { get; set; }
        public int Duration { get; set; }
        public string FormattedDuration { get; set; }
        public string CallType { get; set; }
        public bool IsInitiator { get; set; } = true;
    }

    public class UpdateGroupModel
    {
        public int GroupId { get; set; }
        public string GroupName { get; set; }
        public IFormFile GroupImage { get; set; }
    }
}