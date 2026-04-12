// ========================================
// REALTIME-CHAT.JS - UTILITY FUNCTIONS ONLY
// SignalR connection and message handlers are managed exclusively by Index.cshtml
// This file only provides shared utility functions.
// ========================================

console.log("✅ realtime-chat.js utility functions loaded (handlers managed by Index.cshtml)");

// ========================================
// HELPER FUNCTIONS FOR MESSAGE DISPLAY
// ========================================

// Function to move chat to top of list
function moveChatToTop(chatId, type) {
    const list = document.getElementById('userList');
    if (!list) {
        console.error("❌ moveChatToTop: 'userList' element not found!");
        return;
    }

    let selector = '';
    // Ensure chatId is treated as string for selector
    const idString = String(chatId);

    if (type === 'user') {
        selector = `li.user-item[data-user-id="${idString}"]`;
    } else {
        selector = `li.user-item[data-group-id="${idString}"]`;
    }

    console.log(`🔄 Attempting to move chat to top: Type=${type}, ID=${idString}`);

    const item = list.querySelector(selector);
    if (item) {
        // Update timestamp to now to keep it at top if re-sorted
        const now = new Date().toISOString();
        item.setAttribute('data-timestamp', now);
        try {
            const key = 'chatLastActivity';
            const raw = localStorage.getItem(key);
            const map = raw ? JSON.parse(raw) : {};
            map[`${type}:${idString}`] = now;
            localStorage.setItem(key, JSON.stringify(map));
        } catch (e) { }

        // Also update the specific attributes used in the user's snippet for compatibility
        if (type === 'user') {
            item.setAttribute('data-last-message-time', now);
        } else {
            item.setAttribute('data-last-activity-time', now);
        }

        // Move to top
        list.insertBefore(item, list.firstChild);

        console.log(`✅ Moved chat ${idString} to top`);
    } else {
        console.warn(`⚠️ moveChatToTop: Item not found for ${type} ID: ${chatId}. Selector: ${selector}`);
    }
}

function appendMessageToChat(messageData, isCurrentUserSender) {
    const chatMessages = document.getElementById('chatMessages');
    if (!chatMessages) return;

    const messageDiv = document.createElement('div');
    messageDiv.className = isCurrentUserSender ? 'message sent' : 'message received';

    let messageContent = '';

    // Handle image messages
    if (messageData.imagePath) {
        messageContent = `
            <div class="message-bubble">
                <img src="${messageData.imagePath}" alt="Image" class="message-image" onclick="openImageModal('${messageData.imagePath}')" style="max-width: 200px; cursor: pointer; border-radius: 8px;" onerror="this.style.display='none'">
                <div class="message-time">${formatMessageTime(messageData.sentAt)}</div>
            </div>
        `;
    }
    // Handle file messages
    else if (messageData.filePath) {
        messageContent = `
            <div class="message-bubble">
                <a href="${messageData.filePath}" download="${messageData.fileOriginalName || messageData.fileName}" class="file-download">
                    📎 ${messageData.fileOriginalName || messageData.fileName}
                </a>
                <div class="message-time">${formatMessageTime(messageData.sentAt)}</div>
            </div>
        `;
    }
    // Handle text messages
    else if (messageData.message) {
        messageContent = `
            <div class="message-bubble">
                <div class="message-text">${escapeHtml(messageData.message)}</div>
                <div class="message-time">${formatMessageTime(messageData.sentAt)}</div>
            </div>
        `;
    }

    messageDiv.innerHTML = messageContent;
    chatMessages.appendChild(messageDiv);
}

function appendGroupMessageToChat(messageData, isCurrentUserSender) {
    const chatMessages = document.getElementById('chatMessages');
    if (!chatMessages) return;

    const messageDiv = document.createElement('div');
    messageDiv.className = isCurrentUserSender ? 'message sent' : 'message received';

    let messageContent = '';

    // Add sender name for group messages (only for received messages)
    const senderNameHtml = !isCurrentUserSender ? `<div class="message-sender">${escapeHtml(messageData.senderName)}</div>` : '';

    // Handle image messages
    if (messageData.imagePath) {
        messageContent = `
            ${senderNameHtml}
            <div class="message-bubble">
                <img src="${messageData.imagePath}" alt="Image" class="message-image" onclick="openImageModal('${messageData.imagePath}')" style="max-width: 200px; cursor: pointer; border-radius: 8px;" onerror="this.style.display='none'">
                <div class="message-time">${formatMessageTime(messageData.sentAt)}</div>
            </div>
        `;
    }
    // Handle file messages
    else if (messageData.filePath) {
        messageContent = `
            ${senderNameHtml}
            <div class="message-bubble">
                <a href="${messageData.filePath}" download="${messageData.fileName}" class="file-download">
                    📎 ${messageData.fileName}
                </a>
                <div class="message-time">${formatMessageTime(messageData.sentAt)}</div>
            </div>
        `;
    }
    // Handle text messages
    else if (messageData.message) {
        messageContent = `
            ${senderNameHtml}
            <div class="message-bubble">
                <div class="message-text">${escapeHtml(messageData.message)}</div>
                <div class="message-time">${formatMessageTime(messageData.sentAt)}</div>
            </div>
        `;
    }

    messageDiv.innerHTML = messageContent;
    chatMessages.appendChild(messageDiv);
}

function scrollToBottom() {
    const chatMessages = document.getElementById('chatMessages');
    if (chatMessages) {
        chatMessages.scrollTop = chatMessages.scrollHeight;
    }
}

function formatMessageTime(sentAt) {
    const date = new Date(sentAt);
    const hours = date.getHours().toString().padStart(2, '0');
    const minutes = date.getMinutes().toString().padStart(2, '0');
    return `${hours}:${minutes}`;
}

function escapeHtml(unsafe) {
    if (!unsafe) return '';
    return unsafe
        .replace(/&/g, "&amp;")
        .replace(/</g, "&lt;")
        .replace(/>/g, "&gt;")
        .replace(/"/g, "&quot;")
        .replace(/'/g, "&#039;");
}

// ========================================
// MARK MESSAGES AS READ
// ========================================

// Function to sort chat list based on timestamp
function sortChatList() {
    const list = document.getElementById('userList');
    if (!list) return;

    // Get all list items that are chats (exclude separators if any)
    const items = Array.from(list.querySelectorAll('li.user-item'));

    // Sort items based on data-timestamp
    items.sort((a, b) => {
        const timeA = a.getAttribute('data-timestamp') || '0001-01-01';
        const timeB = b.getAttribute('data-timestamp') || '0001-01-01';
        return new Date(timeB) - new Date(timeA); // Descending order (newest first)
    });

    // Re-append items in sorted order
    items.forEach(item => list.appendChild(item));
    console.log("✅ Chat list sorted by time");
}

console.log("✅ Real-time chat script loaded");

// Run initial sort immediately to prevent FOUC
if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', sortChatList);
} else {
    sortChatList();
}
